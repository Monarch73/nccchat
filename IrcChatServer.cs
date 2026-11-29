using System;
using System.Net;
using System.Net.Sockets;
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

		private readonly Server chatServer;
		private readonly IrcSettings settings;
		private readonly DateTime createdAtUtc = DateTime.UtcNow;
		private readonly TcpListener listener;

		private Thread acceptThread;
		private int running = 0;

		public IrcChatServer(Server chatServer, IrcSettings settings)
		{
			this.chatServer = chatServer ?? throw new ArgumentNullException(nameof(chatServer));
			this.settings = settings ?? new IrcSettings();
			this.listener = new TcpListener(IPAddress.Any, this.settings.Port);
		}

		public void Start()
		{
			if (Interlocked.Exchange(ref running, 1) != 0)
			{
				return;
			}

			this.listener.Start();

			this.acceptThread = new Thread(AcceptLoop)
			{
				IsBackground = true,
				Name = "IrcChatServerAcceptLoop"
			};
			this.acceptThread.Start();

			string idleText = this.settings.IdleTimeout > TimeSpan.Zero
				? ((int)this.settings.IdleTimeout.TotalSeconds) + "s"
				: "disabled";
			string pingText = this.settings.PingInterval > TimeSpan.Zero
				? ((int)this.settings.PingInterval.TotalSeconds) + "s"
				: "disabled";
			Console.WriteLine("IRC Chat Server started on 0.0.0.0:{0} (server: {1}, auto-join #Lobby: {2}, ping: {3}, idle timeout: {4}).",
				this.settings.Port,
				this.settings.ServerName,
				this.settings.AutoJoinLobby ? "on" : "off",
				pingText,
				idleText);
		}

		public void Stop()
		{
			if (Interlocked.Exchange(ref running, 0) == 0)
			{
				return;
			}

			try { this.listener.Stop(); } catch { }
		}

		public void Dispose()
		{
			Stop();
		}

		private void AcceptLoop()
		{
			while (Volatile.Read(ref running) == 1)
			{
				TcpClient tcpClient;
				try
				{
					tcpClient = this.listener.AcceptTcpClient();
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
						Console.WriteLine("IRC accept error: " + ex.Message);
					}
					continue;
				}

				HandleAcceptedClient(tcpClient);
			}
		}

		private void HandleAcceptedClient(TcpClient tcpClient)
		{
			try
			{
				if (!(tcpClient.Client?.RemoteEndPoint is IPEndPoint remoteEndPoint))
				{
					tcpClient.Close();
					return;
				}

				ConfigureSocket(tcpClient.Client);
				string ip = remoteEndPoint.Address.ToString();

				if (!Server.TryRegisterClient(
					ip,
					slotNumber => new IrcClient(tcpClient, this.chatServer, slotNumber, this.settings, this.createdAtUtc),
					out IrcClient ircClient,
					out bool ipAlreadyConnected,
					out int connectedCount))
				{
					if (ipAlreadyConnected)
					{
						SendErrorAndClose(tcpClient, DuplicateIpError);
					}
					else
					{
						tcpClient.Close();
					}
					return;
				}

				Console.WriteLine("Connected clients: " + connectedCount + " (IRC)");
				ThreadPool.QueueUserWorkItem(_ => ircClient.Run());
			}
			catch (ServerFullException)
			{
				SendErrorAndClose(tcpClient, ServerFullError);
			}
			catch (Exception ex)
			{
				Console.WriteLine("Error initializing IRC client connection: " + ex.Message);
				try { tcpClient.Close(); } catch { }
			}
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
