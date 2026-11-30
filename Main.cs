using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace chat
{
	class MainClass
	{
		public static void Main(string[] args)
		{
			int port = ResolvePort(args.Length > 0 ? args[0] : null, "CHAT_PORT", defaultPort: 9000, allowZeroToDisable: false);
			int sshPort = ResolvePort(args.Length > 1 ? args[1] : null, "CHAT_SSH_PORT", defaultPort: 2222, allowZeroToDisable: true);

			SshSettings sshSettings = AppConfig.LoadSshSettings();
			IrcSettings ircSettings = AppConfig.LoadIrcSettings(args.Length > 2 ? args[2] : null);
			WebSettings webSettings = AppConfig.LoadWebSettings(args.Length > 3 ? args[3] : null);

			Console.WriteLine("Telnet port used: " + port);
			Console.WriteLine("SSH port used: " + (sshPort > 0 ? sshPort.ToString() : "disabled"));
			if (sshPort > 0)
			{
				Console.WriteLine("SSH idle timeout: " + (sshSettings.IdleTimeout > TimeSpan.Zero ? ((int)sshSettings.IdleTimeout.TotalSeconds) + "s" : "disabled"));
				Console.WriteLine("SSH keepalive interval: " + (sshSettings.KeepaliveInterval > TimeSpan.Zero ? ((int)sshSettings.KeepaliveInterval.TotalSeconds) + "s" : "disabled"));
			}
			Console.WriteLine("IRC port used: " + (ircSettings.Port > 0 ? ircSettings.Port.ToString() : "disabled"));
			Console.WriteLine("IRC TLS port used: " + (ircSettings.TlsPort > 0 ? ircSettings.TlsPort.ToString() : "disabled"));
			if (ircSettings.IsEnabled)
			{
				Console.WriteLine("IRC server name: " + ircSettings.ServerName);
				Console.WriteLine("IRC ping interval: " + (ircSettings.PingInterval > TimeSpan.Zero ? ((int)ircSettings.PingInterval.TotalSeconds) + "s" : "disabled"));
				Console.WriteLine("IRC idle timeout: " + (ircSettings.IdleTimeout > TimeSpan.Zero ? ((int)ircSettings.IdleTimeout.TotalSeconds) + "s" : "disabled"));
			}
			Console.WriteLine("Web port used: " + (webSettings.IsEnabled ? webSettings.Port.ToString() : "disabled"));
			if (webSettings.IsEnabled)
			{
				if (!string.IsNullOrEmpty(webSettings.PublicHost))
				{
					Console.WriteLine("Web public host: " + webSettings.PublicHost + (webSettings.EnforceCanonicalHost ? " (canonical host enforced)" : string.Empty));
				}
				Console.WriteLine("Web idle timeout: " + (webSettings.IdleTimeout > TimeSpan.Zero ? ((int)webSettings.IdleTimeout.TotalSeconds) + "s" : "disabled"));
				Console.WriteLine("Web keepalive interval: " + (webSettings.PingInterval > TimeSpan.Zero ? ((int)webSettings.PingInterval.TotalSeconds) + "s" : "disabled"));
			}

			byte[] rejectMessage = Encoding.ASCII.GetBytes("You are not allowed to connect multiple times, sorry.\r\n");
			byte[] serverFullMessage = Encoding.ASCII.GetBytes("Server is full. Please check back later.\r\n");

			// Initialize database early so any startup issues surface immediately
			UserDB db = UserDB.GetInstance();

			Dictionary<int, IChatClient> clients = new Dictionary<int, IChatClient>();
			Server sv = new Server(clients);
			TcpListener tcpServer = NetworkHelper.CreateAndStartListener(port, out bool telnetDualStack);

			SshChatServer sshServer = null;
			if (sshPort > 0)
			{
				sshServer = new SshChatServer(sshPort, sv, rejectMessage, serverFullMessage, sshSettings);
				sshServer.Start();
			}

			IrcChatServer ircServer = null;
			if (ircSettings.IsEnabled)
			{
				ircServer = new IrcChatServer(sv, ircSettings);
				ircServer.Start();
			}

			WebChatServer webServer = null;
			if (webSettings.IsEnabled)
			{
				WebTransportPortsDto transportPorts = new WebTransportPortsDto
				{
					TelnetPort = port,
					SshPort = sshPort,
					IrcPort = ircSettings.Port,
					IrcTlsPort = ircSettings.TlsPort
				};
				webServer = new WebChatServer(sv, webSettings, ircSettings.ServerName, transportPorts);
				webServer.Start();
			}

			int running = 1;
			void RequestShutdown()
			{
				if (Interlocked.Exchange(ref running, 0) == 1)
				{
					Console.WriteLine("\nShutting down chat server...");
					try { tcpServer.Stop(); } catch { }
					try { sshServer?.Stop(); } catch { }
					try { ircServer?.Stop(); } catch { }
					try { webServer?.Stop(); } catch { }
				}
			}

			Console.CancelKeyPress += (sender, e) =>
			{
				e.Cancel = true;
				RequestShutdown();
			};

			using PosixSignalRegistration sigTermReg = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
			{
				ctx.Cancel = true;
				RequestShutdown();
			});

			Console.WriteLine("Telnet Chat Server started on {0}.", NetworkHelper.FormatListenEndpoint(tcpServer.LocalEndpoint, telnetDualStack));

			try
			{
				while (Volatile.Read(ref running) == 1)
				{
					TcpClient tcpClient;
					try
					{
						tcpClient = tcpServer.AcceptTcpClient();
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
						Console.WriteLine("Accept error: " + ex.Message);
						continue;
					}

					try
					{
						if (!(tcpClient.Client.RemoteEndPoint is IPEndPoint remoteEndPoint))
						{
							tcpClient.Close();
							continue;
						}

						string ip = NetworkHelper.NormalizeIp(remoteEndPoint.Address);

						if (!Server.TryRegisterClient(
							ip,
							slotNumber => new TelnetClient(tcpClient, sv, slotNumber),
							out TelnetClient telnetClient,
							out bool ipAlreadyConnected,
							out int connectedCount))
						{
							if (ipAlreadyConnected)
							{
								SendAndClose(tcpClient, rejectMessage);
							}
							else
							{
								tcpClient.Close();
							}
							continue;
						}

						Console.WriteLine("Connected clients: " + connectedCount + " (Telnet)");
						ThreadPool.QueueUserWorkItem(_ => telnetClient.Run());
					}
					catch (ServerFullException)
					{
						SendAndClose(tcpClient, serverFullMessage);
					}
					catch (Exception ex)
					{
						Console.WriteLine("Error initializing client connection: " + ex.Message);
						try { tcpClient.Close(); } catch { }
					}
				}
			}
			finally
			{
				webServer?.Dispose();
				ircServer?.Dispose();
				sshServer?.Dispose();
				sv.Stop();
				try { tcpServer.Stop(); } catch { }
				db.Dispose();
			}
		}

		private static int ResolvePort(string cliArg, string envVarName, int defaultPort, bool allowZeroToDisable)
		{
			string raw = !string.IsNullOrWhiteSpace(cliArg)
				? cliArg.Trim()
				: Environment.GetEnvironmentVariable(envVarName)?.Trim();

			if (string.IsNullOrEmpty(raw))
			{
				return defaultPort;
			}

			if (allowZeroToDisable &&
			    (string.Equals(raw, "0", StringComparison.OrdinalIgnoreCase) ||
			     string.Equals(raw, "off", StringComparison.OrdinalIgnoreCase) ||
			     string.Equals(raw, "disabled", StringComparison.OrdinalIgnoreCase)))
			{
				return 0;
			}

			if (int.TryParse(raw, out int parsed) && parsed >= 1 && parsed <= 65535)
			{
				return parsed;
			}

			Console.WriteLine("Invalid port value '{0}' for {1}, falling back to default port {2}.", raw, envVarName, defaultPort);
			return defaultPort;
		}

		private static void SendAndClose(TcpClient tcpClient, byte[] message)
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
				// Ignore write errors while rejecting a client
			}
			finally
			{
				try { tcpClient.Close(); } catch { }
			}
		}
	}
}
