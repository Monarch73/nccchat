using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using FxSsh;
using FxSsh.Services;

namespace chat
{
	public class SshTransport : IClientTransport
	{
		private const int MaxMissedKeepaliveProbes = 3;
		private static readonly TimeSpan MaxTimerDelay = TimeSpan.FromMilliseconds(int.MaxValue - 1);
		private static readonly byte[] IdleTimeoutMessage = Encoding.ASCII.GetBytes("\r\nDisconnected due to inactivity.\r\n");

		private readonly Session session;
		private readonly SessionChannel channel;
		private readonly TimeSpan idleTimeout;
		private readonly TimeSpan keepaliveInterval;
		private readonly Func<Session, uint?> getInboundPacketSequence;
		private readonly object stateLock = new object();
		private readonly object writeLock = new object();
		private readonly Queue<byte[]> pendingData = new Queue<byte[]>();

		private Action<byte[], int> onDataReceived;
		private Action onClosed;
		private Timer keepaliveTimer;
		private Timer idleTimer;
		private long lastUserActivityTimestamp;
		private uint? lastProbeInboundSeq;
		private bool awaitingKeepaliveReply = false;
		private int missedKeepaliveProbes = 0;
		private int keepaliveTickInProgress = 0;
		private bool started = false;
		private bool remoteClosed = false;
		private int closed = 0;
		private volatile string disconnectDescription = "Good Bye";

		public string RemoteIp { get; }
		public bool RequiresTelnetNegotiation => false;

		public SshTransport(Session session, SessionChannel channel, string remoteIp)
			: this(session, channel, remoteIp, TimeSpan.Zero, TimeSpan.Zero, null)
		{
		}

		public SshTransport(
			Session session,
			SessionChannel channel,
			string remoteIp,
			TimeSpan idleTimeout,
			TimeSpan keepaliveInterval,
			Func<Session, uint?> getInboundPacketSequence = null)
		{
			this.session = session ?? throw new ArgumentNullException(nameof(session));
			this.channel = channel ?? throw new ArgumentNullException(nameof(channel));
			this.RemoteIp = remoteIp;
			this.idleTimeout = idleTimeout > TimeSpan.Zero ? idleTimeout : TimeSpan.Zero;
			this.keepaliveInterval = keepaliveInterval > TimeSpan.Zero ? keepaliveInterval : TimeSpan.Zero;
			this.getInboundPacketSequence = getInboundPacketSequence;
			this.lastUserActivityTimestamp = Stopwatch.GetTimestamp();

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

				if (!alreadyClosed)
				{
					Volatile.Write(ref lastUserActivityTimestamp, Stopwatch.GetTimestamp());
					StartTimersLocked();

					if (pendingData.Count > 0)
					{
						buffered = new List<byte[]>(pendingData.Count);
						while (pendingData.Count > 0)
						{
							buffered.Add(pendingData.Dequeue());
						}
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

		private void StartTimersLocked()
		{
			if (this.keepaliveInterval > TimeSpan.Zero && this.keepaliveTimer == null)
			{
				TimeSpan period = ClampTimerDelay(this.keepaliveInterval);
				this.lastProbeInboundSeq = this.getInboundPacketSequence?.Invoke(this.session);
				this.awaitingKeepaliveReply = false;
				this.missedKeepaliveProbes = 0;
				this.keepaliveTimer = new Timer(OnKeepaliveTick, null, period, period);
			}

			if (this.idleTimeout > TimeSpan.Zero && this.idleTimer == null)
			{
				TimeSpan due = ClampTimerDelay(this.idleTimeout);
				this.idleTimer = new Timer(OnIdleTimeoutCheck, null, due, Timeout.InfiniteTimeSpan);
			}
		}

		private void OnKeepaliveTick(object state)
		{
			if (Interlocked.Exchange(ref keepaliveTickInProgress, 1) != 0)
			{
				return;
			}

			try
			{
				if (Volatile.Read(ref closed) != 0 || channel.ClientClosed || channel.ServerClosed)
				{
					return;
				}

				uint? currentSeq = this.getInboundPacketSequence?.Invoke(this.session);
				if (this.awaitingKeepaliveReply && currentSeq.HasValue && this.lastProbeInboundSeq.HasValue)
				{
					if (currentSeq.Value != this.lastProbeInboundSeq.Value)
					{
						this.missedKeepaliveProbes = 0;
						this.awaitingKeepaliveReply = false;
					}
					else
					{
						this.missedKeepaliveProbes++;
						if (this.missedKeepaliveProbes >= MaxMissedKeepaliveProbes)
						{
							Console.WriteLine("SSH client {0} did not respond to {1} keepalive probes; disconnecting.",
								this.RemoteIp ?? "unknown", this.missedKeepaliveProbes);
							this.disconnectDescription = "Keepalive timeout";
							HandleRemoteClosed(this, EventArgs.Empty);
							return;
						}
					}
				}

				if (currentSeq.HasValue)
				{
					this.lastProbeInboundSeq = currentSeq.Value;
					this.awaitingKeepaliveReply = true;
				}

				try
				{
					this.session.SendGlobalKeepalive();
				}
				catch
				{
					if (Volatile.Read(ref closed) == 0)
					{
						this.disconnectDescription = "Keepalive failed";
						HandleRemoteClosed(this, EventArgs.Empty);
					}
				}
			}
			finally
			{
				Interlocked.Exchange(ref keepaliveTickInProgress, 0);
			}
		}

		private void OnIdleTimeoutCheck(object state)
		{
			if (Volatile.Read(ref closed) != 0)
			{
				return;
			}

			TimeSpan elapsed = Stopwatch.GetElapsedTime(Volatile.Read(ref lastUserActivityTimestamp));
			if (elapsed < this.idleTimeout)
			{
				TimeSpan remaining = this.idleTimeout - elapsed;
				if (remaining < TimeSpan.FromMilliseconds(50))
				{
					remaining = TimeSpan.FromMilliseconds(50);
				}

				lock (stateLock)
				{
					if (!remoteClosed && Volatile.Read(ref closed) == 0 && this.idleTimer != null)
					{
						try
						{
							this.idleTimer.Change(ClampTimerDelay(remaining), Timeout.InfiniteTimeSpan);
						}
						catch (ObjectDisposedException)
						{
						}
					}
				}
				return;
			}

			lock (stateLock)
			{
				if (remoteClosed || Volatile.Read(ref closed) != 0)
				{
					return;
				}
			}

			Console.WriteLine("SSH client {0} idle for {1}s; disconnecting.",
				this.RemoteIp ?? "unknown", (int)this.idleTimeout.TotalSeconds);
			TryWrite(IdleTimeoutMessage, 0, IdleTimeoutMessage.Length);
			this.disconnectDescription = "Idle timeout";
			HandleRemoteClosed(this, EventArgs.Empty);
		}

		private static TimeSpan ClampTimerDelay(TimeSpan delay)
		{
			return delay > MaxTimerDelay ? MaxTimerDelay : delay;
		}

		private void HandleDataReceived(object sender, ReadOnlyMemory<byte> data)
		{
			if (data.IsEmpty || Volatile.Read(ref closed) != 0)
			{
				return;
			}

			Volatile.Write(ref lastUserActivityTimestamp, Stopwatch.GetTimestamp());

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

			Timer keepaliveToDispose;
			Timer idleToDispose;
			lock (stateLock)
			{
				keepaliveToDispose = this.keepaliveTimer;
				this.keepaliveTimer = null;
				idleToDispose = this.idleTimer;
				this.idleTimer = null;
			}

			try { keepaliveToDispose?.Dispose(); } catch { }
			try { idleToDispose?.Dispose(); } catch { }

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
				session.Disconnect(DisconnectReason.ByApplication, this.disconnectDescription);
			}
			catch { }
		}
	}
}
