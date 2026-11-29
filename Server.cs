using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace chat
{
	public class MessageItem
	{
		public string message;
		public TelnetClient client;
	}

	public class ServerFullException : Exception
	{
	}

	public class Server
	{
		private static readonly object telnetsLock = new object();
		private static Dictionary<int, TelnetClient> telnets = new Dictionary<int, TelnetClient>();

		private readonly BlockingCollection<MessageItem> messageQueue = new BlockingCollection<MessageItem>();
		private readonly Thread workerThread;

		public void Add(MessageItem item)
		{
			if (item == null || messageQueue.IsAddingCompleted)
			{
				return;
			}

			try
			{
				messageQueue.Add(item);
			}
			catch (InvalidOperationException)
			{
				// Queue completed during server shutdown
			}
		}

		public Server(Dictionary<int, TelnetClient> telnets)
		{
			lock (telnetsLock)
			{
				Server.telnets = telnets ?? new Dictionary<int, TelnetClient>();
			}

			this.workerThread = new Thread(this.Run)
			{
				IsBackground = true,
				Name = "ChatServerMessageLoop"
			};
			this.workerThread.Start();
		}

		public void Stop()
		{
			messageQueue.CompleteAdding();

			List<TelnetClient> snapshot = GetClientSnapshot();
			foreach (TelnetClient client in snapshot)
			{
				client.Disconnect();
			}

			lock (telnetsLock)
			{
				telnets.Clear();
			}
		}

		private void Run()
		{
			foreach (MessageItem messageItem in messageQueue.GetConsumingEnumerable())
			{
				try
				{
					ProcessItem(messageItem);
				}
				catch (Exception ex)
				{
					Console.WriteLine("Error processing message: " + ex);
				}
			}
		}

		private void ProcessItem(MessageItem item)
		{
			if (item == null || item.client == null || string.IsNullOrEmpty(item.message))
			{
				return;
			}

			if (item.message.Length > 1 && item.message[0] == '.')
			{
				if (!item.client.chatCommands.ProcessCommand(item))
				{
					item.client.SendToUser("Unknown command - try .h for help.\r\n");
				}
				return;
			}

			if (item.message.Length >= 2 && item.message[0] == '!' && item.message[1] >= '0' && item.message[1] <= '9')
			{
				int numberEnd = 1;
				while (numberEnd < item.message.Length && item.message[numberEnd] >= '0' && item.message[numberEnd] <= '9')
				{
					numberEnd++;
				}

				// Only treat as whisper if digits end the string or are followed by a space (so "!100% agree" goes to chat)
				if (numberEnd == item.message.Length || item.message[numberEnd] == ' ')
				{
					if (!int.TryParse(item.message.Substring(1, numberEnd - 1), out int number))
					{
						item.client.SendToUser("No such user.\r\n");
						return;
					}

					string whisperBody = numberEnd < item.message.Length
						? item.message.Substring(numberEnd + 1).Trim()
						: string.Empty;

					if (whisperBody.Length == 0)
					{
						item.client.SendToUser("Usage: !<userNumber> <message>\r\n");
						return;
					}

					if (number == item.client.slotNumber)
					{
						item.client.SendToUser("Cannot whisper in your own ear.\r\n");
						return;
					}

					TelnetClient target = GetTelById(number);
					if (target != null && target.clientState == TelnetClient.ClientStates.TEXT)
					{
						string messageOriginator = string.Format("Whisper to ({0}) {1}: {2}", target.slotNumber, target.username, whisperBody);
						string messageTarget = string.Format("({0}) {1} {2}: {3}", item.client.slotNumber, item.client.username, item.client.userPrefs.GetWhisperText(), whisperBody);

						// Send message to target atomically with backspace / line buffer redraw
						target.SendInterruptWhisper(messageTarget, target.userPrefs.IsWhisperHighlighting());

						// Send confirmation to originator
						if (item.client.userPrefs.IsWhisperHighlighting())
						{
							item.client.SendLineToUserHighlight(messageOriginator);
						}
						else
						{
							item.client.SendLineToUser(item.client.getTimestampString() + messageOriginator);
						}
					}
					else
					{
						item.client.SendToUser("No such user.\r\n");
					}

					return;
				}
			}

			sendToChannel(
				string.Format("({0}) {1} {2}: {3}\r\n",
					item.client.slotNumber,
					item.client.username,
					item.client.userPrefs.GetSayText(),
					item.message),
				item.client.userPrefs.GetChannelNumber());
		}

		public static bool TryRegisterClient(
			string ip,
			Func<int, TelnetClient> clientFactory,
			out TelnetClient createdClient,
			out bool ipAlreadyConnected,
			out int connectedCount)
		{
			lock (telnetsLock)
			{
				foreach (TelnetClient existing in telnets.Values)
				{
					if (existing != null && existing.HasIp(ip))
					{
						createdClient = null;
						ipAlreadyConnected = true;
						connectedCount = telnets.Count;
						return false;
					}
				}

				int slotNumber = FindFreeSlotLocked();
				createdClient = clientFactory(slotNumber);
				telnets.Add(slotNumber, createdClient);
				ipAlreadyConnected = false;
				connectedCount = telnets.Count;
				return true;
			}
		}

		// Removes user and promotes a replacement channel operator if needed
		public static bool RemoveMe(TelnetClient telnetclientToRemove)
		{
			bool removed = RemoveMe(telnetclientToRemove, out TelnetClient promotedOp);
			NotifyPromotedOp(promotedOp);
			return removed;
		}

		public static bool RemoveMe(TelnetClient telnetclientToRemove, out TelnetClient promotedChannelOp)
		{
			promotedChannelOp = null;
			if (telnetclientToRemove == null || telnetclientToRemove.slotNumber == 0)
			{
				return false;
			}

			lock (telnetsLock)
			{
				if (telnets.TryGetValue(telnetclientToRemove.slotNumber, out TelnetClient existing) &&
				    ReferenceEquals(existing, telnetclientToRemove))
				{
					telnets.Remove(telnetclientToRemove.slotNumber);
					promotedChannelOp = TransferChannelOpLocked(telnetclientToRemove);
					return true;
				}

				return false;
			}
		}

		public static void NotifyPromotedOp(TelnetClient promotedOp)
		{
			if (promotedOp != null)
			{
				promotedOp.SendInterruptMessage("--- Previous channel operator left. You are the channel operator now! ---\r\n");
			}
		}

		public static List<TelnetClient> GetClientSnapshot()
		{
			lock (telnetsLock)
			{
				return new List<TelnetClient>(telnets.Values);
			}
		}

		public static bool TryClaimUsername(TelnetClient client, string candidate)
		{
			lock (telnetsLock)
			{
				foreach (TelnetClient existing in telnets.Values)
				{
					if (existing.clientState == TelnetClient.ClientStates.TEXT &&
					    string.Equals(existing.username, candidate, StringComparison.OrdinalIgnoreCase))
					{
						return false;
					}
				}

				client.username = candidate;
				client.userPrefs.SetAlias(candidate);
				client.clientState = TelnetClient.ClientStates.TEXT;
				return true;
			}
		}

		public static TelnetClient UpgradeOnlineUserToAdmin(string username)
		{
			lock (telnetsLock)
			{
				foreach (TelnetClient client in telnets.Values)
				{
					if (client.clientState == TelnetClient.ClientStates.TEXT &&
					    client.userState == TelnetClient.UserStates.USER &&
					    string.Equals(client.username, username, StringComparison.OrdinalIgnoreCase))
					{
						client.userState = TelnetClient.UserStates.ADMIN;
						return client;
					}
				}
				return null;
			}
		}

		public static bool TryCreateChannel(
			TelnetClient creator,
			string channelName,
			out int channelNumber,
			out bool noFreeSlot,
			out bool nameExists,
			out TelnetClient promotedOldChannelOp)
		{
			channelNumber = 0;
			noFreeSlot = false;
			nameExists = false;
			promotedOldChannelOp = null;

			lock (telnetsLock)
			{
				// Lobby is always reserved as channel 0
				if (string.Equals(channelName, "Lobby", StringComparison.OrdinalIgnoreCase))
				{
					nameExists = true;
					return false;
				}

				foreach (TelnetClient client in telnets.Values)
				{
					if (string.Equals(client.userPrefs.GetChannelName(), channelName, StringComparison.OrdinalIgnoreCase))
					{
						nameExists = true;
						return false;
					}
				}

				for (int i = 1; i <= 255; i++)
				{
					if (!IsChannelNumberUsedLocked(i))
					{
						channelNumber = i;
						break;
					}
				}

				if (channelNumber == 0)
				{
					noFreeSlot = true;
					return false;
				}

				promotedOldChannelOp = TransferChannelOpLocked(creator);

				creator.userPrefs.SetChannelnumber(channelNumber);
				creator.userPrefs.SetChannelName(channelName);
				creator.userPrefs.SetChannelOp(true);
				creator.userPrefs.SetChannelPassword("");
				return true;
			}
		}

		public static bool TrySwitchChannel(
			TelnetClient client,
			int targetChannelNumber,
			string suppliedPassword,
			out string targetChannelName,
			out string errorMessage,
			out TelnetClient promotedOldChannelOp)
		{
			targetChannelName = "";
			errorMessage = null;
			promotedOldChannelOp = null;

			lock (telnetsLock)
			{
				if (targetChannelNumber == client.userPrefs.GetChannelNumber())
				{
					errorMessage = string.Format("--- You are already on channel '({0}) {1}'! ---\r\n",
						targetChannelNumber, GetChannelNameLocked(targetChannelNumber));
					return false;
				}

				if (targetChannelNumber == 0)
				{
					promotedOldChannelOp = TransferChannelOpLocked(client);
					targetChannelName = "Lobby";
					client.userPrefs.SetChannelName(targetChannelName);
					client.userPrefs.SetChannelOp(false);
					client.userPrefs.SetChannelnumber(0);
					client.userPrefs.SetChannelPassword("");
					return true;
				}

				if (!IsChannelNumberUsedLocked(targetChannelNumber))
				{
					errorMessage = string.Format("--- Sorry, I cannot find a channel number '{0}' ---\r\n", targetChannelNumber);
					return false;
				}

				string requiredPassword = GetChannelPasswordLocked(targetChannelNumber);
				if (!string.Equals(suppliedPassword ?? "", requiredPassword, StringComparison.Ordinal))
				{
					errorMessage = "--- Sorry, wrong Password / Password expected ---\r\n";
					return false;
				}

				targetChannelName = GetChannelNameLocked(targetChannelNumber);
				promotedOldChannelOp = TransferChannelOpLocked(client);

				client.userPrefs.SetChannelOp(false);
				client.userPrefs.SetChannelPassword("");
				client.userPrefs.SetChannelName(targetChannelName);
				client.userPrefs.SetChannelnumber(targetChannelNumber);
				return true;
			}
		}

		public static bool TryDropUserFromChannel(
			TelnetClient requester,
			int targetSlot,
			out TelnetClient target,
			out string errorMessage,
			out TelnetClient promotedChannelOp)
		{
			target = null;
			errorMessage = null;
			promotedChannelOp = null;

			lock (telnetsLock)
			{
				if (!requester.userPrefs.IsChannelOP())
				{
					errorMessage = "--- You do not own this channel ---\r\n";
					return false;
				}

				if (targetSlot <= 0 || !telnets.TryGetValue(targetSlot, out target) || target.clientState != TelnetClient.ClientStates.TEXT)
				{
					target = null;
					errorMessage = "--- Sorry, user cannot be found ---\r\n";
					return false;
				}

				if (target.userPrefs.GetChannelNumber() != requester.userPrefs.GetChannelNumber())
				{
					errorMessage = string.Format("--- User ({0}) {1} is not on your channel ---\r\n", targetSlot, target.username);
					target = null;
					return false;
				}

				if (ReferenceEquals(target, requester))
				{
					promotedChannelOp = TransferChannelOpLocked(requester);
				}

				target.userPrefs.SetChannelName("Lobby");
				target.userPrefs.SetChannelnumber(0);
				target.userPrefs.SetChannelOp(false);
				target.userPrefs.SetChannelPassword("");
				return true;
			}
		}

		public static bool TryChangeChannelOp(
			TelnetClient requester,
			int targetSlot,
			out TelnetClient target,
			out string channelPassword,
			out string errorMessage)
		{
			target = null;
			channelPassword = "";
			errorMessage = null;

			lock (telnetsLock)
			{
				if (!requester.userPrefs.IsChannelOP())
				{
					errorMessage = "--- You do not own this channel ---\r\n";
					return false;
				}

				if (targetSlot == requester.slotNumber)
				{
					errorMessage = "--- You already own this channel ---\r\n";
					return false;
				}

				if (targetSlot <= 0 || !telnets.TryGetValue(targetSlot, out target) || target.clientState != TelnetClient.ClientStates.TEXT)
				{
					target = null;
					errorMessage = "--- Sorry, user cannot be found ---\r\n";
					return false;
				}

				if (target.userPrefs.GetChannelNumber() != requester.userPrefs.GetChannelNumber())
				{
					errorMessage = string.Format("--- User ({0}) {1} is not on your channel ---\r\n", targetSlot, target.username);
					target = null;
					return false;
				}

				channelPassword = requester.userPrefs.GetChannelPassword();
				requester.userPrefs.SetChannelOp(false);
				requester.userPrefs.SetChannelPassword("");
				target.userPrefs.SetChannelOp(true);
				target.userPrefs.SetChannelPassword(channelPassword);
				return true;
			}
		}

		public static void sendToChannel(string message, int currentChannelNumber)
		{
			List<TelnetClient> snapshot = GetClientSnapshot();
			foreach (TelnetClient telnet in snapshot)
			{
				if (telnet.clientState == TelnetClient.ClientStates.TEXT &&
				    telnet.userPrefs.GetChannelNumber() == currentChannelNumber)
				{
					telnet.SendInterruptMessage(message);
				}
			}
		}

		// writes to all / broadcast
		public static void SendAll(string message)
		{
			List<TelnetClient> snapshot = GetClientSnapshot();
			foreach (TelnetClient telnet in snapshot)
			{
				if (telnet.clientState == TelnetClient.ClientStates.TEXT)
				{
					telnet.SendInterruptMessage(message);
				}
			}
		}

		public static int FindFreeSlot()
		{
			lock (telnetsLock)
			{
				return FindFreeSlotLocked();
			}
		}

		public static TelnetClient GetTelById(int id)
		{
			lock (telnetsLock)
			{
				return telnets.TryGetValue(id, out TelnetClient telnetClient) ? telnetClient : null;
			}
		}

		private static int FindFreeSlotLocked()
		{
			int slotNumber = 1;
			while (telnets.ContainsKey(slotNumber) && slotNumber < 1000)
			{
				slotNumber++;
			}
			if (slotNumber >= 1000)
			{
				throw new ServerFullException();
			}
			return slotNumber;
		}

		private static bool IsChannelNumberUsedLocked(int channelNumber)
		{
			foreach (TelnetClient client in telnets.Values)
			{
				if (client.userPrefs.GetChannelNumber() == channelNumber)
				{
					return true;
				}
			}
			return false;
		}

		private static string GetChannelNameLocked(int channelNumber)
		{
			if (channelNumber == 0)
			{
				return "Lobby";
			}

			foreach (TelnetClient client in telnets.Values)
			{
				if (client.userPrefs.GetChannelNumber() == channelNumber)
				{
					return client.userPrefs.GetChannelName();
				}
			}
			return "";
		}

		private static string GetChannelPasswordLocked(int channelNumber)
		{
			foreach (TelnetClient client in telnets.Values)
			{
				if (client.userPrefs.GetChannelNumber() == channelNumber &&
				    client.userPrefs.IsChannelOP())
				{
					return client.userPrefs.GetChannelPassword();
				}
			}
			return "";
		}

		private static TelnetClient TransferChannelOpLocked(TelnetClient leavingOp)
		{
			if (leavingOp == null || !leavingOp.userPrefs.IsChannelOP())
			{
				return null;
			}

			int oldChannel = leavingOp.userPrefs.GetChannelNumber();
			if (oldChannel == 0)
			{
				leavingOp.userPrefs.SetChannelOp(false);
				leavingOp.userPrefs.SetChannelPassword("");
				return null;
			}

			string oldPassword = leavingOp.userPrefs.GetChannelPassword();
			leavingOp.userPrefs.SetChannelOp(false);
			leavingOp.userPrefs.SetChannelPassword("");

			TelnetClient replacement = null;
			foreach (TelnetClient candidate in telnets.Values)
			{
				if (!ReferenceEquals(candidate, leavingOp) &&
				    candidate.clientState == TelnetClient.ClientStates.TEXT &&
				    candidate.userPrefs.GetChannelNumber() == oldChannel)
				{
					if (replacement == null || candidate.slotNumber < replacement.slotNumber)
					{
						replacement = candidate;
					}
				}
			}

			if (replacement != null)
			{
				replacement.userPrefs.SetChannelOp(true);
				replacement.userPrefs.SetChannelPassword(oldPassword);
			}

			return replacement;
		}
	}
}
