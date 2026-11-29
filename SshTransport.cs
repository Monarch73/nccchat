using System;
using System.Collections.Generic;
using System.Threading;
using FxSsh;
using FxSsh.Services;

namespace chat
{
	public class SshTransport : IClientTransport
	{
		private readonly Session session;
		private readonly SessionChannel channel;
		private readonly object stateLock = new object();
		private readonly object writeLock = new object();
		private readonly Queue<byte[]> pendingData = new Queue<byte[]>();

		private Action<byte[], int> onDataReceived;
		private Action onClosed;
		private bool started = false;
		private bool remoteClosed = false;
		private int closed = 0;

		public string RemoteIp { get; }
		public bool RequiresTelnetNegotiation => false;

		public SshTransport(Session session, SessionChannel channel, string remoteIp)
		{
			this.session = session ?? throw new ArgumentNullException(nameof(session));
			this.channel = channel ?? throw new ArgumentNullException(nameof(channel));
			this.RemoteIp = remoteIp;

			this.channel.DataReceived += HandleDataReceived;
			this.channel.EofReceived += HandleRemoteClosed;
			this.channel.CloseReceived += HandleRemoteClosed;
			this.session.Disconnected += HandleRemoteClosed;
		}

		public void Start(Action<byte[], int> onDataReceived, Action onClosed)
		{
			List<byte[]> buffered = null;
			bool alreadyClosed;

			lock (stateLock)
			{
				this.onDataReceived = onDataReceived;
				this.onClosed = onClosed;
				this.started = true;
				alreadyClosed = this.remoteClosed || Volatile.Read(ref closed) != 0;

				if (!alreadyClosed && pendingData.Count > 0)
				{
					buffered = new List<byte[]>(pendingData.Count);
					while (pendingData.Count > 0)
					{
						buffered.Add(pendingData.Dequeue());
					}
				}
			}

			if (buffered != null)
			{
				foreach (byte[] chunk in buffered)
				{
					if (Volatile.Read(ref closed) != 0)
					{
						break;
					}
					onDataReceived?.Invoke(chunk, chunk.Length);
				}
			}

			if (alreadyClosed)
			{
				onClosed?.Invoke();
			}
		}

		private void HandleDataReceived(object sender, ReadOnlyMemory<byte> data)
		{
			if (data.IsEmpty || Volatile.Read(ref closed) != 0)
			{
				return;
			}

			byte[] copy = data.ToArray();
			Action<byte[], int> callback = null;

			lock (stateLock)
			{
				if (remoteClosed || Volatile.Read(ref closed) != 0)
				{
					return;
				}

				if (!started)
				{
					pendingData.Enqueue(copy);
					return;
				}

				callback = this.onDataReceived;
			}

			callback?.Invoke(copy, copy.Length);
		}

		private void HandleRemoteClosed(object sender, EventArgs e)
		{
			Action closeCallback = null;
			lock (stateLock)
			{
				if (remoteClosed)
				{
					return;
				}
				remoteClosed = true;
				if (started)
				{
					closeCallback = this.onClosed;
				}
			}

			closeCallback?.Invoke();
		}

		public bool TryWrite(byte[] data, int offset, int count)
		{
			if (data == null || count <= 0)
			{
				return true;
			}

			lock (writeLock)
			{
				if (Volatile.Read(ref closed) != 0 || channel.ClientClosed || channel.ServerClosed)
				{
					return false;
				}

				try
				{
					channel.SendData(new ReadOnlyMemory<byte>(data, offset, count));
					return true;
				}
				catch
				{
					return false;
				}
			}
		}

		public bool TryWriteByte(byte value)
		{
			return TryWrite(new byte[] { value }, 0, 1);
		}

		public void Close()
		{
			if (Interlocked.Exchange(ref closed, 1) != 0)
			{
				return;
			}

			try { this.channel.DataReceived -= HandleDataReceived; } catch { }
			try { this.channel.EofReceived -= HandleRemoteClosed; } catch { }
			try { this.channel.CloseReceived -= HandleRemoteClosed; } catch { }
			try { this.session.Disconnected -= HandleRemoteClosed; } catch { }

			lock (writeLock)
			{
				try
				{
					if (!channel.ServerMarkedEof && !channel.ServerClosed)
					{
						channel.SendEof();
					}
				}
				catch { }

				try
				{
					if (!channel.ServerClosed)
					{
						channel.SendClose(0);
					}
				}
				catch { }
			}

			try
			{
				session.Disconnect(DisconnectReason.ByApplication, "Good Bye");
			}
			catch { }
		}
	}
}
