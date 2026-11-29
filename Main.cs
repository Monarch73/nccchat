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
			int port = 9000;
			if (args.Length > 0)
			{
				if (int.TryParse(args[0], out int parsedPort) && parsedPort >= 1 && parsedPort <= 65535)
				{
					port = parsedPort;
				}
				else
				{
					Console.WriteLine("Invalid port argument '{0}', falling back to default port {1}.", args[0], port);
				}
			}
			else
			{
				string envPort = Environment.GetEnvironmentVariable("CHAT_PORT");
				if (!string.IsNullOrWhiteSpace(envPort))
				{
					if (int.TryParse(envPort.Trim(), out int parsedEnvPort) && parsedEnvPort >= 1 && parsedEnvPort <= 65535)
					{
						port = parsedEnvPort;
					}
					else
					{
						Console.WriteLine("Invalid CHAT_PORT '{0}', falling back to default port {1}.", envPort, port);
					}
				}
			}
			Console.WriteLine("Port used: " + port);

			byte[] rejectMessage = Encoding.ASCII.GetBytes("You are not allowed to connect multiple times, sorry.\r\n");
			byte[] serverFullMessage = Encoding.ASCII.GetBytes("Server is full. Please check back later.\r\n");

			// Initialize database early so any startup issues surface immediately
			UserDB db = UserDB.GetInstance();

			Dictionary<int, TelnetClient> telnets = new Dictionary<int, TelnetClient>();
			Server sv = new Server(telnets);
			TcpListener tcpServer = new TcpListener(IPAddress.Any, port);
			tcpServer.Start();

			int running = 1;
			void RequestShutdown()
			{
				if (Interlocked.Exchange(ref running, 0) == 1)
				{
					Console.WriteLine("\nShutting down chat server...");
					try { tcpServer.Stop(); } catch { }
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

			Console.WriteLine("Chat Server started on {0}.", tcpServer.LocalEndpoint);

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

						string ip = remoteEndPoint.Address.ToString();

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

						Console.WriteLine("Connected clients: " + connectedCount);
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
				sv.Stop();
				try { tcpServer.Stop(); } catch { }
				db.Dispose();
			}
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
