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

		private readonly SshServer sshServer;
		private readonly Server chatServer;
		private readonly byte[] rejectMessage;
		private readonly byte[] serverFullMessage;
		private readonly int port;

		public SshChatServer(int port, Server chatServer, byte[] rejectMessage, byte[] serverFullMessage)
		{
			this.port = port;
			this.chatServer = chatServer ?? throw new ArgumentNullException(nameof(chatServer));
			this.rejectMessage = rejectMessage ?? Encoding.ASCII.GetBytes("You are not allowed to connect multiple times, sorry.\r\n");
			this.serverFullMessage = serverFullMessage ?? Encoding.ASCII.GetBytes("Server is full. Please check back later.\r\n");

			this.sshServer = new SshServer(new StartingInfo(IPAddress.Any, port, "SSH-2.0-nccchat"));

			LoadOrGenerateHostKeys(this.sshServer);

			this.sshServer.ConnectionAccepted += OnConnectionAccepted;
			this.sshServer.ExceptionRaised += (_, ex) =>
			{
				// Ignore routine disconnect exceptions from abrupt SSH client drops
				if (!(ex is ObjectDisposedException || ex is IOException || ex is SocketException || ex is SshConnectionException))
				{
					Console.WriteLine("SSH error: " + ex.Message);
				}
			};
		}

		public void Start()
		{
			this.sshServer.Start();
			Console.WriteLine("SSH Chat Server started on 0.0.0.0:{0}.", this.port);
		}

		public void Stop()
		{
			try { this.sshServer.Stop(); } catch { }
		}

		public void Dispose()
		{
			try { this.sshServer.Dispose(); } catch { }
		}

		private static void LoadOrGenerateHostKeys(SshServer server)
		{
			string keyDir = ResolveHostKeyDirectory();
			Directory.CreateDirectory(keyDir);

			string ecdsaPath = Path.Combine(keyDir, "ssh_host_ecdsa_key.pem");
			string rsaPath = Path.Combine(keyDir, "ssh_host_rsa_key.pem");

			string ecdsaPem = LoadOrCreateKeyFile(ecdsaPath, () => KeyGenerator.GenerateECDsaKeyPem("nistp256"));
			string rsaPem = LoadOrCreateKeyFile(rsaPath, () => KeyGenerator.GenerateRsaKeyPem(2048));

			server.AddHostKey("ecdsa-sha2-nistp256", ecdsaPem);
			server.AddHostKey("rsa-sha2-256", rsaPem);
			server.AddHostKey("rsa-sha2-512", rsaPem);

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

			try
			{
				session.ConfigureKeepalive(TimeSpan.FromSeconds(60));
			}
			catch { }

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
					connectionService.PtyReceived += (_, _) => { };
					connectionService.CommandOpened += (_, args) =>
					{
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
				SshTransport transport = new SshTransport(session, args.Channel, remoteIp);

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
					return endPoint.Address.ToString();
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
