using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;

namespace chat
{
	public class IrcChatServer : IDisposable
	{
		private static readonly byte[] DuplicateIpError =
			Encoding.UTF8.GetBytes("ERROR :Closing Link: You are not allowed to connect multiple times, sorry.\r\n");
		private static readonly byte[] ServerFullError =
			Encoding.UTF8.GetBytes("ERROR :Closing Link: Server is full. Please check back later.\r\n");
		private static readonly byte[] TooManyPendingError =
			Encoding.UTF8.GetBytes("ERROR :Closing Link: Too many pending connections. Please try again later.\r\n");

		private readonly Server chatServer;
		private readonly IrcSettings settings;
		private readonly DateTime createdAtUtc = DateTime.UtcNow;

		private TcpListener plainListener;
		private TcpListener tlsListener;
		private X509Certificate2 tlsCertificate;
		private Thread plainAcceptThread;
		private Thread tlsAcceptThread;
		private int pendingConnections = 0;
		private int running = 0;

		public IrcChatServer(Server chatServer, IrcSettings settings)
		{
			this.chatServer = chatServer ?? throw new ArgumentNullException(nameof(chatServer));
			this.settings = settings ?? new IrcSettings();

			if (this.settings.TlsPort > 0)
			{
				this.tlsCertificate = LoadOrGenerateTlsCertificate(this.settings);
			}
		}

		public void Start()
		{
			if (Interlocked.Exchange(ref running, 1) != 0)
			{
				return;
			}

			bool plainDualStack = false;
			bool tlsDualStack = false;
			try
			{
				if (this.settings.Port > 0)
				{
					this.plainListener = NetworkHelper.CreateAndStartListener(this.settings.Port, out plainDualStack);
				}

				if (this.settings.TlsPort > 0)
				{
					this.tlsListener = NetworkHelper.CreateAndStartListener(this.settings.TlsPort, out tlsDualStack);
				}
			}
			catch
			{
				try { this.plainListener?.Stop(); } catch { }
				try { this.tlsListener?.Stop(); } catch { }
				this.plainListener = null;
				this.tlsListener = null;
				Interlocked.Exchange(ref running, 0);
				throw;
			}

			string idleText = this.settings.IdleTimeout > TimeSpan.Zero
				? ((int)this.settings.IdleTimeout.TotalSeconds) + "s"
				: "disabled";
			string pingText = this.settings.PingInterval > TimeSpan.Zero
				? ((int)this.settings.PingInterval.TotalSeconds) + "s"
				: "disabled";
			string floodText = this.settings.FloodLinesPerSecond > 0
				? string.Format("{0}/s (burst {1})", this.settings.FloodLinesPerSecond, this.settings.FloodBurst)
				: "disabled";

			if (this.plainListener != null)
			{
				this.plainAcceptThread = new Thread(() => AcceptLoop(this.plainListener, useTls: false))
				{
					IsBackground = true,
					Name = "IrcChatServerAcceptLoop"
				};
				this.plainAcceptThread.Start();

				Console.WriteLine("IRC Chat Server started on {0} (server: {1}, auto-join #Lobby: {2}, ping: {3}, idle timeout: {4}, flood: {5}).",
					NetworkHelper.FormatListenEndpoint(this.plainListener.LocalEndpoint, plainDualStack),
					this.settings.ServerName,
					this.settings.AutoJoinLobby ? "on" : "off",
					pingText,
					idleText,
					floodText);
			}

			if (this.tlsListener != null)
			{
				this.tlsAcceptThread = new Thread(() => AcceptLoop(this.tlsListener, useTls: true))
				{
					IsBackground = true,
					Name = "IrcChatServerTlsAcceptLoop"
				};
				this.tlsAcceptThread.Start();

				Console.WriteLine("IRC TLS Chat Server started on {0} (cert CN: {1}, thumbprint: {2}).",
					NetworkHelper.FormatListenEndpoint(this.tlsListener.LocalEndpoint, tlsDualStack),
					this.tlsCertificate?.Subject ?? "unknown",
					this.tlsCertificate?.Thumbprint ?? "unknown");
			}
		}

		public void Stop()
		{
			if (Interlocked.Exchange(ref running, 0) == 0)
			{
				return;
			}

			try { this.plainListener?.Stop(); } catch { }
			try { this.tlsListener?.Stop(); } catch { }
		}

		public void Dispose()
		{
			Stop();
			try { this.tlsCertificate?.Dispose(); } catch { }
			this.tlsCertificate = null;
		}

		private void AcceptLoop(TcpListener activeListener, bool useTls)
		{
			while (Volatile.Read(ref running) == 1)
			{
				TcpClient tcpClient;
				try
				{
					tcpClient = activeListener.AcceptTcpClient();
				}
				catch (SocketException) when (Volatile.Read(ref running) == 0)
				{
					break;
				}
				catch (ObjectDisposedException) when (Volatile.Read(ref running) == 0)
				{
					break;
				}
				catch (Exception ex)
				{
					if (Volatile.Read(ref running) == 1)
					{
						Console.WriteLine("IRC{0} accept error: {1}", useTls ? " TLS" : "", ex.Message);
					}
					continue;
				}

				HandleAcceptedClient(tcpClient, useTls);
			}
		}

		private void HandleAcceptedClient(TcpClient tcpClient, bool useTls)
		{
			bool pendingIncremented = false;
			int pendingReleased = 0;
			void ReleasePending()
			{
				if (pendingIncremented && Interlocked.Exchange(ref pendingReleased, 1) == 0)
				{
					Interlocked.Decrement(ref pendingConnections);
				}
			}

			try
			{
				if (!(tcpClient.Client?.RemoteEndPoint is IPEndPoint remoteEndPoint))
				{
					tcpClient.Close();
					return;
				}

				int currentPending = Interlocked.Increment(ref pendingConnections);
				pendingIncremented = true;
				if (currentPending > this.settings.MaxPendingConnections)
				{
					ReleasePending();
					if (!useTls)
					{
						SendErrorAndClose(tcpClient, TooManyPendingError);
					}
					else
					{
						try { tcpClient.Close(); } catch { }
					}
					return;
				}

				ConfigureSocket(tcpClient.Client);
				string ip = NetworkHelper.NormalizeIp(remoteEndPoint.Address);

				if (!Server.TryRegisterClient(
					ip,
					slotNumber => new IrcClient(
						tcpClient,
						this.chatServer,
						slotNumber,
						this.settings,
						this.createdAtUtc,
						useTls ? this.tlsCertificate : null,
						ReleasePending),
					out IrcClient ircClient,
					out bool ipAlreadyConnected,
					out int connectedCount))
				{
					ReleasePending();
					if (ipAlreadyConnected && !useTls)
					{
						SendErrorAndClose(tcpClient, DuplicateIpError);
					}
					else
					{
						try { tcpClient.Close(); } catch { }
					}
					return;
				}

				Console.WriteLine("Connected clients: " + connectedCount + (useTls ? " (IRC-TLS)" : " (IRC)"));
				ThreadPool.QueueUserWorkItem(_ => ircClient.Run());
			}
			catch (ServerFullException)
			{
				ReleasePending();
				if (!useTls)
				{
					SendErrorAndClose(tcpClient, ServerFullError);
				}
				else
				{
					try { tcpClient.Close(); } catch { }
				}
			}
			catch (Exception ex)
			{
				ReleasePending();
				Console.WriteLine("Error initializing IRC client connection: " + ex.Message);
				try { tcpClient.Close(); } catch { }
			}
		}

		private static X509Certificate2 LoadOrGenerateTlsCertificate(IrcSettings settings)
		{
			if (!string.IsNullOrWhiteSpace(settings.TlsCertPath))
			{
				string certPath = settings.TlsCertPath.Trim();
				if (!File.Exists(certPath))
				{
					throw new FileNotFoundException("IRC TLS certificate file not found.", certPath);
				}

				string ext = Path.GetExtension(certPath);
				if (string.Equals(ext, ".pfx", StringComparison.OrdinalIgnoreCase) ||
				    string.Equals(ext, ".p12", StringComparison.OrdinalIgnoreCase))
				{
					Console.WriteLine("Loaded IRC TLS PKCS#12 certificate: " + Path.GetFullPath(certPath));
					return X509CertificateLoader.LoadPkcs12FromFile(certPath, settings.TlsCertPassword);
				}

				string keyPath = !string.IsNullOrWhiteSpace(settings.TlsKeyPath)
					? settings.TlsKeyPath.Trim()
					: certPath;
				if (!File.Exists(keyPath))
				{
					throw new FileNotFoundException("IRC TLS private key file not found.", keyPath);
				}

				string certPem = File.ReadAllText(certPath, Encoding.ASCII);
				string keyPem = File.ReadAllText(keyPath, Encoding.ASCII);
				Console.WriteLine("Loaded IRC TLS PEM certificate: " + Path.GetFullPath(certPath));
				return CreateServerCertificateFromPem(certPem, keyPem);
			}

			string certDir = ResolveTlsCertDirectory();
			Directory.CreateDirectory(certDir);

			string autoCertPath = Path.Combine(certDir, "irc_tls_cert.pem");
			string autoKeyPath = Path.Combine(certDir, "irc_tls_key.pem");

			if (File.Exists(autoCertPath) && File.Exists(autoKeyPath))
			{
				string existingCertPem = File.ReadAllText(autoCertPath, Encoding.ASCII);
				string existingKeyPem = File.ReadAllText(autoKeyPath, Encoding.ASCII);
				Console.WriteLine("IRC TLS certificate directory: " + Path.GetFullPath(certDir));
				return CreateServerCertificateFromPem(existingCertPem, existingKeyPem);
			}

			using ECDsa ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
			CertificateRequest req = new CertificateRequest(
				"CN=" + settings.ServerName,
				ecdsa,
				HashAlgorithmName.SHA256);

			req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
			req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
			req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
				new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));

			SubjectAlternativeNameBuilder san = new SubjectAlternativeNameBuilder();
			san.AddDnsName(settings.ServerName);
			if (!string.Equals(settings.ServerName, "localhost", StringComparison.OrdinalIgnoreCase))
			{
				san.AddDnsName("localhost");
			}
			san.AddIpAddress(IPAddress.Loopback);
			san.AddIpAddress(IPAddress.IPv6Loopback);
			req.CertificateExtensions.Add(san.Build());

			DateTimeOffset now = DateTimeOffset.UtcNow;
			using X509Certificate2 generated = req.CreateSelfSigned(now.AddDays(-1), now.AddYears(5));

			string newCertPem = generated.ExportCertificatePem();
			string newKeyPem = ecdsa.ExportPkcs8PrivateKeyPem();

			File.WriteAllText(autoCertPath, newCertPem, Encoding.ASCII);
			File.WriteAllText(autoKeyPath, newKeyPem, Encoding.ASCII);

			if (!OperatingSystem.IsWindows())
			{
				try
				{
					File.SetUnixFileMode(autoKeyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
				}
				catch
				{
				}
			}

			Console.WriteLine("Generated new IRC TLS certificate: " + Path.GetFullPath(autoCertPath));
			return CreateServerCertificateFromPem(newCertPem, newKeyPem);
		}

		private static X509Certificate2 CreateServerCertificateFromPem(string certPem, string keyPem)
		{
			// Re-importing via PKCS#12 ensures SslStream works reliably on both Windows (SChannel) and Linux/macOS (OpenSSL)
			using X509Certificate2 ephemeral = X509Certificate2.CreateFromPem(certPem, keyPem);
			byte[] pfxBytes = ephemeral.Export(X509ContentType.Pkcs12);
			return X509CertificateLoader.LoadPkcs12(pfxBytes, password: null);
		}

		private static string ResolveTlsCertDirectory()
		{
			string explicitDir = Environment.GetEnvironmentVariable("CHAT_IRC_TLS_CERT_DIR");
			if (!string.IsNullOrWhiteSpace(explicitDir))
			{
				return explicitDir.Trim();
			}

			string sshKeyDir = Environment.GetEnvironmentVariable("CHAT_SSH_KEY_DIR");
			if (!string.IsNullOrWhiteSpace(sshKeyDir))
			{
				return sshKeyDir.Trim();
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

		private static void ConfigureSocket(Socket socket)
		{
			try { socket.NoDelay = true; } catch { }
			try { socket.SendTimeout = 30_000; } catch { }
			try { socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true); } catch { }
			TrySetTcpOption(socket, SocketOptionName.TcpKeepAliveTime, 60);
			TrySetTcpOption(socket, SocketOptionName.TcpKeepAliveInterval, 10);
			TrySetTcpOption(socket, SocketOptionName.TcpKeepAliveRetryCount, 3);
		}

		private static void TrySetTcpOption(Socket socket, SocketOptionName optionName, int value)
		{
			try
			{
				socket.SetSocketOption(SocketOptionLevel.Tcp, optionName, value);
			}
			catch
			{
			}
		}

		private static void SendErrorAndClose(TcpClient tcpClient, byte[] message)
		{
			try
			{
				using (NetworkStream stream = tcpClient.GetStream())
				{
					stream.Write(message, 0, message.Length);
				}
			}
			catch
			{
			}
			finally
			{
				try { tcpClient.Close(); } catch { }
			}
		}
	}
}
