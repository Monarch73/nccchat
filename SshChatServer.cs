using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using FxSsh;
using FxSsh.Services;

namespace chat
{
	public class SshChatServer : IDisposable
	{
		private static readonly FieldInfo SessionSocketField =
			typeof(Session).GetField("_socket", BindingFlags.Instance | BindingFlags.NonPublic);
		private static readonly FieldInfo SessionTimeoutField =
			typeof(Session).GetField("_timeout", BindingFlags.Instance | BindingFlags.NonPublic);
		private static readonly FieldInfo SessionInboundSequenceField =
			typeof(Session).GetField("_inboundPacketSequence", BindingFlags.Instance | BindingFlags.NonPublic);

		// -1 microsecond (-10 ticks): FxSsh.Session.WaitForSocket passes -1 to Socket.Poll (infinite wait)
		// instead of its hardcoded 30s timeout or int.MaxValue (~35.8m) cap, while SetSocketOptions casts -0.001ms to 0.
		private static readonly TimeSpan InfiniteSessionPollTimeout = TimeSpan.FromTicks(-10);
		private static readonly TimeSpan PreShellOpenTimeout = TimeSpan.FromSeconds(30);

		private readonly Server chatServer;
		private readonly SshSettings sshSettings;
		private readonly byte[] rejectMessage;
		private readonly byte[] serverFullMessage;
		private readonly int port;
		private readonly string ecdsaHostKeyPem;
		private readonly string rsaHostKeyPem;

		private SshServer sshServer;
		private bool isDualStack;

		public SshChatServer(
			int port,
			Server chatServer,
			byte[] rejectMessage,
			byte[] serverFullMessage,
			SshSettings sshSettings = null)
		{
			this.port = port;
			this.chatServer = chatServer ?? throw new ArgumentNullException(nameof(chatServer));
			this.sshSettings = sshSettings ?? new SshSettings();
			this.rejectMessage = rejectMessage ?? Encoding.ASCII.GetBytes("You are not allowed to connect multiple times, sorry.\r\n");
			this.serverFullMessage = serverFullMessage ?? Encoding.ASCII.GetBytes("Server is full. Please check back later.\r\n");

			LoadOrGenerateHostKeys(out this.ecdsaHostKeyPem, out this.rsaHostKeyPem);

			this.isDualStack = Socket.OSSupportsIPv6;
			this.sshServer = CreateSshServer(this.isDualStack ? IPAddress.IPv6Any : IPAddress.Any);
		}

		public void Start()
		{
			try
			{
				this.sshServer.Start();
			}
			catch (SocketException ex) when (this.isDualStack && NetworkHelper.IsIPv6UnsupportedError(ex))
			{
				try { this.sshServer.Dispose(); } catch { }
				this.isDualStack = false;
				this.sshServer = CreateSshServer(IPAddress.Any);
				this.sshServer.Start();
			}

			string idleText = this.sshSettings.IdleTimeout > TimeSpan.Zero
				? ((int)this.sshSettings.IdleTimeout.TotalSeconds) + "s"
				: "disabled";
			string keepaliveText = this.sshSettings.KeepaliveInterval > TimeSpan.Zero
				? ((int)this.sshSettings.KeepaliveInterval.TotalSeconds) + "s"
				: "disabled";
			string endpointText = this.isDualStack
				? "[::]:" + this.port + " (dual-stack IPv4/IPv6)"
				: "0.0.0.0:" + this.port;
			Console.WriteLine("SSH Chat Server started on {0} (idle timeout: {1}, keepalive: {2}).",
				endpointText, idleText, keepaliveText);
		}

		public void Stop()
		{
			try { this.sshServer?.Stop(); } catch { }
		}

		public void Dispose()
		{
			try { this.sshServer?.Dispose(); } catch { }
		}

		private SshServer CreateSshServer(IPAddress bindAddress)
		{
			SshServer server = new SshServer(new StartingInfo(bindAddress, this.port, "SSH-2.0-nccchat"));
			server.AddHostKey("ecdsa-sha2-nistp256", this.ecdsaHostKeyPem);
			server.AddHostKey("rsa-sha2-256", this.rsaHostKeyPem);
			server.AddHostKey("rsa-sha2-512", this.rsaHostKeyPem);
			server.ConnectionAccepted += OnConnectionAccepted;
			server.ExceptionRaised += (_, ex) =>
			{
				// Ignore routine disconnect exceptions from abrupt SSH client drops
				if (!(ex is ObjectDisposedException || ex is IOException || ex is SocketException || ex is SshConnectionException))
				{
					Console.WriteLine("SSH error: " + ex.Message);
				}
			};
			return server;
		}

		private static void LoadOrGenerateHostKeys(out string ecdsaPem, out string rsaPem)
		{
			string keyDir = ResolveHostKeyDirectory();
			Directory.CreateDirectory(keyDir);

			string ecdsaPath = Path.Combine(keyDir, "ssh_host_ecdsa_key.pem");
			string rsaPath = Path.Combine(keyDir, "ssh_host_rsa_key.pem");

			ecdsaPem = LoadOrCreateKeyFile(ecdsaPath, () => KeyGenerator.GenerateECDsaKeyPem("nistp256"));
			rsaPem = LoadOrCreateKeyFile(rsaPath, () => KeyGenerator.GenerateRsaKeyPem(2048));

			Console.WriteLine("SSH host keys directory: " + Path.GetFullPath(keyDir));
		}

		private static string ResolveHostKeyDirectory()
		{
			string explicitDir = Environment.GetEnvironmentVariable("CHAT_SSH_KEY_DIR");
			if (!string.IsNullOrWhiteSpace(explicitDir))
			{
				return explicitDir.Trim();
			}

			string dbPath = Environment.GetEnvironmentVariable("CHAT_DB_PATH");
			if (!string.IsNullOrWhiteSpace(dbPath))
			{
				string dbDir = Path.GetDirectoryName(dbPath.Trim());
				if (!string.IsNullOrEmpty(dbDir))
				{
					return dbDir;
				}
			}

			return ".";
		}

		private static string LoadOrCreateKeyFile(string filePath, Func<string> generator)
		{
			if (File.Exists(filePath))
			{
				return File.ReadAllText(filePath, Encoding.ASCII);
			}

			string pem = generator();
			File.WriteAllText(filePath, pem, Encoding.ASCII);

			if (!OperatingSystem.IsWindows())
			{
				try
				{
					File.SetUnixFileMode(filePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
				}
				catch
				{
					// Best-effort restrictive permissions on Unix host keys
				}
			}

			Console.WriteLine("Generated new SSH host key: " + Path.GetFullPath(filePath));
			return pem;
		}

		private void OnConnectionAccepted(object sender, Session session)
		{
			string remoteIp = TryGetRemoteIp(session);
			string authenticatedUsername = null;
			Timer preShellTimer = null;
			int sessionClosedOrShellOpened = 0;

			void CancelPreShellTimer()
			{
				Interlocked.Exchange(ref sessionClosedOrShellOpened, 1);
				Timer timer = Interlocked.Exchange(ref preShellTimer, null);
				try { timer?.Dispose(); } catch { }
			}

			session.Disconnected += (_, _) => CancelPreShellTimer();

			session.ServiceRegistered += (_, service) =>
			{
				if (service is UserAuthService authService)
				{
					// Accept SSH login as any username without requiring an SSH password
					authService.EnableNoneAuth = true;
					authService.UserAuth += (_, args) =>
					{
						if (!string.IsNullOrWhiteSpace(args.Username))
						{
							authenticatedUsername = args.Username;
						}
						args.Result = true;
					};
				}
				else if (service is ConnectionService connectionService)
				{
					// Runs synchronously on Session.EstablishConnection's thread after auth succeeds,
					// before the next ReceiveMessage() poll: lift FxSsh's hardcoded 30s read timeout
					// and enable OS-level TCP keepalives while keeping a 30s guard until a shell opens.
					ConfigureEstablishedSessionSocket(session);

					if (Volatile.Read(ref sessionClosedOrShellOpened) == 0)
					{
						Timer guard = new Timer(_ =>
						{
							if (Interlocked.Exchange(ref sessionClosedOrShellOpened, 1) == 0)
							{
								try { session.Disconnect(DisconnectReason.ByApplication, "No shell opened"); } catch { }
							}
						}, null, PreShellOpenTimeout, Timeout.InfiniteTimeSpan);

						Timer previous = Interlocked.Exchange(ref preShellTimer, guard);
						try { previous?.Dispose(); } catch { }

						if (Volatile.Read(ref sessionClosedOrShellOpened) != 0)
						{
							CancelPreShellTimer();
						}
					}

					connectionService.PtyReceived += (_, _) => { };
					connectionService.CommandOpened += (_, args) =>
					{
						if (string.Equals(args.ShellType, "shell", StringComparison.OrdinalIgnoreCase))
						{
							CancelPreShellTimer();
						}
						HandleCommandOpened(session, remoteIp, authenticatedUsername, args);
					};
				}
			};
		}

		private void HandleCommandOpened(Session session, string remoteIp, string fallbackUsername, CommandRequestedArgs args)
		{
			// Only allow interactive shell sessions (deny exec/sftp/etc.)
			if (!string.Equals(args.ShellType, "shell", StringComparison.OrdinalIgnoreCase))
			{
				args.Agreed = false;
				return;
			}

			args.Agreed = true;

			string sshUsername = !string.IsNullOrWhiteSpace(args.AttachedUserAuthArgs?.Username)
				? args.AttachedUserAuthArgs.Username
				: fallbackUsername;

			try
			{
				SshTransport transport = new SshTransport(
					session,
					args.Channel,
					remoteIp,
					this.sshSettings.IdleTimeout,
					this.sshSettings.KeepaliveInterval,
					TryGetInboundPacketSequence);

				if (!Server.TryRegisterClient(
					remoteIp,
					slotNumber => new TelnetClient(transport, this.chatServer, slotNumber, preselectedUsername: sshUsername),
					out TelnetClient chatClient,
					out bool ipAlreadyConnected,
					out int connectedCount))
				{
					if (ipAlreadyConnected)
					{
						SendRejectAndCloseAsync(transport, this.rejectMessage);
					}
					else
					{
						ThreadPool.QueueUserWorkItem(_ => transport.Close());
					}
					return;
				}

				Console.WriteLine("Connected clients: " + connectedCount + " (SSH)");

				// Defer Run() briefly so FxSsh sends ChannelSuccessMessage before banner data
				ThreadPool.QueueUserWorkItem(_ =>
				{
					Thread.Sleep(25);
					chatClient.Run();
				});
			}
			catch (ServerFullException)
			{
				SshTransport rejectTransport = new SshTransport(session, args.Channel, remoteIp);
				SendRejectAndCloseAsync(rejectTransport, this.serverFullMessage);
			}
			catch (Exception ex)
			{
				Console.WriteLine("Error initializing SSH chat session: " + ex.Message);
				try { session.Disconnect(DisconnectReason.ByApplication, "Initialization error"); } catch { }
			}
		}

		private static void ConfigureEstablishedSessionSocket(Session session)
		{
			try
			{
				SessionTimeoutField?.SetValue(session, InfiniteSessionPollTimeout);
			}
			catch
			{
				// Fallback: SshTransport's keepalive timer still probes under FxSsh's default 30s timeout
			}

			try
			{
				if (SessionSocketField?.GetValue(session) is Socket socket)
				{
					socket.ReceiveTimeout = 0;
					socket.SendTimeout = 30_000;
					socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
					TrySetTcpOption(socket, SocketOptionName.TcpKeepAliveTime, 60);
					TrySetTcpOption(socket, SocketOptionName.TcpKeepAliveInterval, 10);
					TrySetTcpOption(socket, SocketOptionName.TcpKeepAliveRetryCount, 3);
				}
			}
			catch
			{
				// Best-effort socket tuning
			}
		}

		private static void TrySetTcpOption(Socket socket, SocketOptionName optionName, int value)
		{
			try
			{
				socket.SetSocketOption(SocketOptionLevel.Tcp, optionName, value);
			}
			catch
			{
				// Not supported on all platforms/kernels
			}
		}

		private static uint? TryGetInboundPacketSequence(Session session)
		{
			try
			{
				if (SessionInboundSequenceField?.GetValue(session) is uint seq)
				{
					return seq;
				}
			}
			catch
			{
			}

			return null;
		}

		private static void SendRejectAndCloseAsync(SshTransport transport, byte[] message)
		{
			ThreadPool.QueueUserWorkItem(_ =>
			{
				try
				{
					transport.TryWrite(message, 0, message.Length);
				}
				finally
				{
					transport.Close();
				}
			});
		}

		private static string TryGetRemoteIp(Session session)
		{
			try
			{
				if (SessionSocketField?.GetValue(session) is Socket socket &&
				    socket.RemoteEndPoint is IPEndPoint endPoint)
				{
					return NetworkHelper.NormalizeIp(endPoint.Address);
				}
			}
			catch
			{
				// Fallback gracefully if socket already closed
			}

			return null;
		}
	}
}
