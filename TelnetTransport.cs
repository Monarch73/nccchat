using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace chat
{
	public class TelnetTransport : IClientTransport
	{
		private const int BufferLength = 4096;

		private readonly TcpClient tcpClient;
		private readonly byte[] inputBuffer = new byte[BufferLength];
		private readonly object writeLock = new object();

		private NetworkStream stream;
		private int closed = 0;

		public string RemoteIp { get; }
		public bool RequiresTelnetNegotiation => true;

		public TelnetTransport(TcpClient tcpClient)
		{
			this.tcpClient = tcpClient ?? throw new ArgumentNullException(nameof(tcpClient));

			try
			{
				if (tcpClient.Client?.RemoteEndPoint is IPEndPoint endPoint)
				{
					this.RemoteIp = NetworkHelper.NormalizeIp(endPoint.Address);
				}
			}
			catch
			{
				this.RemoteIp = null;
			}
		}

		public void Start(Action<byte[], int> onDataReceived, Action onClosed)
		{
			// Request binary + server echo + linemode negotiation from telnet clients
			byte[] init =
			{
				(byte)IAC.IAC, (byte)IAC.DO, (byte)IAC.BINARY,
				(byte)IAC.IAC, (byte)IAC.WILL, (byte)IAC.ECHO,
				(byte)IAC.IAC, (byte)IAC.DO, (byte)IAC.LINE_MODE
			};

			try
			{
				NetworkStream ns = this.tcpClient.GetStream();
				lock (writeLock)
				{
					if (Volatile.Read(ref closed) != 0)
					{
						return;
					}
					this.stream = ns;
					this.stream.Write(init, 0, init.Length);
				}

				_ = ReadLoopAsync(onDataReceived, onClosed);
			}
			catch (Exception)
			{
				onClosed?.Invoke();
			}
		}

		private async Task ReadLoopAsync(Action<byte[], int> onDataReceived, Action onClosed)
		{
			try
			{
				while (Volatile.Read(ref closed) == 0)
				{
					NetworkStream ns;
					lock (writeLock)
					{
						ns = this.stream;
					}

					if (ns == null)
					{
						break;
					}

					int bytesRead = await ns.ReadAsync(inputBuffer, 0, BufferLength).ConfigureAwait(false);
					if (bytesRead < 1)
					{
						break;
					}

					onDataReceived?.Invoke(inputBuffer, bytesRead);
				}
			}
			catch (ObjectDisposedException)
			{
				Console.WriteLine("User exited");
			}
			catch (IOException)
			{
				Console.WriteLine("User disconnected");
			}
			catch (Exception ex)
			{
				Console.WriteLine("Client read error: " + ex.Message);
			}
			finally
			{
				onClosed?.Invoke();
			}
		}

		public bool TryWrite(byte[] data, int offset, int count)
		{
			lock (writeLock)
			{
				if (Volatile.Read(ref closed) != 0 || this.stream == null)
				{
					return false;
				}

				try
				{
					this.stream.Write(data, offset, count);
					return true;
				}
				catch (IOException)
				{
					return false;
				}
				catch (ObjectDisposedException)
				{
					return false;
				}
			}
		}

		public bool TryWriteByte(byte value)
		{
			lock (writeLock)
			{
				if (Volatile.Read(ref closed) != 0 || this.stream == null)
				{
					return false;
				}

				try
				{
					this.stream.WriteByte(value);
					return true;
				}
				catch (IOException)
				{
					return false;
				}
				catch (ObjectDisposedException)
				{
					return false;
				}
			}
		}

		public void Close()
		{
			if (Interlocked.Exchange(ref closed, 1) != 0)
			{
				return;
			}

			NetworkStream streamToClose;
			lock (writeLock)
			{
				streamToClose = this.stream;
				this.stream = null;
			}

			try { streamToClose?.Close(); } catch { }
			try { this.tcpClient?.Close(); } catch { }
		}
	}
}
