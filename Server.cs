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
		public Action action;
	}

	public class ServerFullException : Exception
	{
	}

	public class Server
	{
		private static readonly object clientsLock = new object();
		private static Dictionary<int, IChatClient> clients = new Dictionary<int, IChatClient>();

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

		public void EnqueueAction(Action action)
		{
			if (action == null)
			{
				return;
			}

			Add(new MessageItem { action = action });
		}

		public Server(Dictionary<int, IChatClient> initialClients)
		{
			lock (clientsLock)
			{
				Server.clients = initialClients ?? new Dictionary<int, IChatClient>();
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

			List<IChatClient> snapshot = GetClientSnapshot();
			foreach (IChatClient client in snapshot)
			{
				client.Disconnect("Server shutting down");
			}

			lock (clientsLock)
			{
				clients.Clear();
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
			if (item == null)
			{
				return;
			}

			if (item.action != null)
			{
				item.action();
				return;
			}

			if (item.client == null || string.IsNullOrEmpty(item.message))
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

					if (number == item.client.SlotNumber)
					{
						item.client.SendToUser("Cannot whisper in your own ear.\r\n");
						return;
					}

					IChatClient target = GetClientById(number);
					if (target != null && target.IsActive)
					{
						SendWhisper(item.client, target, item.client.Prefs.GetWhisperText(), whisperBody);
					}
					else
					{
						item.client.SendToUser("No such user.\r\n");
					}

					return;
				}
			}

			int channelNumber;
			string channelName;
			lock (clientsLock)
			{
				channelNumber = item.client.Prefs.GetChannelNumber();
				channelName = item.client.Prefs.GetChannelName();
			}

			BroadcastChannelMessage(
				item.client,
				channelNumber,
				channelName,
				item.client.Prefs.GetSayText(),
				item.message,
				isAction: false);
		}

		public static bool TryRegisterClient<TClient>(
			string ip,
			Func<int, TClient> clientFactory,
			out TClient createdClient,
			out bool ipAlreadyConnected,
			out int connectedCount) where TClient : class, IChatClient
		{
			lock (clientsLock)
			{
				foreach (IChatClient existing in clients.Values)
				{
					if (existing != null && existing.HasIp(ip))
					{
						createdClient = null;
						ipAlreadyConnected = true;
						connectedCount = clients.Count;
						return false;
					}
				}

				int slotNumber = FindFreeSlotLocked();
				createdClient = clientFactory(slotNumber);
				clients.Add(slotNumber, createdClient);
				ipAlreadyConnected = false;
				connectedCount = clients.Count;
				return true;
			}
		}

		// Removes user and promotes a replacement channel operator if needed
		public static bool RemoveMe(IChatClient clientToRemove)
		{
			bool removed = RemoveMe(clientToRemove, out ChannelOpPromotion? promotedOp);
			NotifyPromotedOp(promotedOp);
			return removed;
		}

		public static bool RemoveMe(IChatClient clientToRemove, out ChannelOpPromotion? promotedChannelOp)
		{
			promotedChannelOp = null;
			if (clientToRemove == null || clientToRemove.SlotNumber == 0)
			{
				return false;
			}

			lock (clientsLock)
			{
				if (clients.TryGetValue(clientToRemove.SlotNumber, out IChatClient existing) &&
				    ReferenceEquals(existing, clientToRemove))
				{
					clients.Remove(clientToRemove.SlotNumber);
					promotedChannelOp = TransferChannelOpLocked(clientToRemove);
					return true;
				}

				return false;
			}
		}

		public static bool IsReservedUsername(string candidate)
		{
			return string.Equals(candidate, "NickServ", StringComparison.OrdinalIgnoreCase) ||
			       string.Equals(candidate, "ChatServ", StringComparison.OrdinalIgnoreCase);
		}

		public static List<IChatClient> GetClientSnapshot()
		{
			lock (clientsLock)
			{
				return new List<IChatClient>(clients.Values);
			}
		}

		public static List<IChatClient> GetChannelMembersSnapshot(int channelNumber)
		{
			List<IChatClient> members = new List<IChatClient>();
			lock (clientsLock)
			{
				foreach (IChatClient client in clients.Values)
				{
					if (client.IsActive && client.Prefs.GetChannelNumber() == channelNumber)
					{
						members.Add(client);
					}
				}
			}

			members.Sort((a, b) => a.SlotNumber.CompareTo(b.SlotNumber));
			return members;
		}

		public static List<ChannelInfo> GetActiveChannelsSnapshot()
		{
			Dictionary<int, (string Name, int Count, bool HasPassword)> channels =
				new Dictionary<int, (string, int, bool)>
				{
					[0] = ("Lobby", 0, false)
				};

			lock (clientsLock)
			{
				foreach (IChatClient client in clients.Values)
				{
					if (!client.IsActive)
					{
						continue;
					}

					int chNo = client.Prefs.GetChannelNumber();
					string chName = chNo == 0 ? "Lobby" : client.Prefs.GetChannelName();
					bool hasPw = client.Prefs.IsChannelOP() && !string.IsNullOrEmpty(client.Prefs.GetChannelPassword());

					if (channels.TryGetValue(chNo, out var existing))
					{
						channels[chNo] = (
							string.IsNullOrEmpty(existing.Name) ? chName : existing.Name,
							existing.Count + 1,
							existing.HasPassword || hasPw);
					}
					else
					{
						channels[chNo] = (chName, 1, hasPw);
					}
				}
			}

			List<ChannelInfo> result = new List<ChannelInfo>(channels.Count);
			foreach (KeyValuePair<int, (string Name, int Count, bool HasPassword)> kv in channels)
			{
				result.Add(new ChannelInfo(kv.Key, kv.Value.Name, kv.Value.Count, kv.Value.HasPassword));
			}

			result.Sort((a, b) => a.Number.CompareTo(b.Number));
			return result;
		}

		public static bool TryFindChannelByName(string channelName, out int channelNumber, out string canonicalName)
		{
			channelNumber = 0;
			canonicalName = "Lobby";

			if (string.IsNullOrWhiteSpace(channelName))
			{
				return false;
			}

			string trimmed = channelName.Trim();
			if (string.Equals(trimmed, "Lobby", StringComparison.OrdinalIgnoreCase))
			{
				channelNumber = 0;
				canonicalName = "Lobby";
				return true;
			}

			string normalizedTarget = NormalizeChannelNameForLookup(trimmed);
			lock (clientsLock)
			{
				foreach (IChatClient client in clients.Values)
				{
					if (!client.IsActive)
					{
						continue;
					}

					int chNo = client.Prefs.GetChannelNumber();
					if (chNo == 0)
					{
						continue;
					}

					string existingName = client.Prefs.GetChannelName();
					if (string.Equals(existingName, trimmed, StringComparison.OrdinalIgnoreCase) ||
					    string.Equals(NormalizeChannelNameForLookup(existingName), normalizedTarget, StringComparison.OrdinalIgnoreCase))
					{
						channelNumber = chNo;
						canonicalName = existingName;
						return true;
					}
				}
			}

			return false;
		}

		public static bool TryClaimUsername(IChatClient client, string candidate)
		{
			if (client == null || string.IsNullOrWhiteSpace(candidate) || IsReservedUsername(candidate))
			{
				return false;
			}

			lock (clientsLock)
			{
				foreach (IChatClient existing in clients.Values)
				{
					if (existing.IsActive &&
					    string.Equals(existing.Username, candidate, StringComparison.OrdinalIgnoreCase))
					{
						return false;
					}
				}

				client.Username = candidate;
				client.Prefs.SetAlias(candidate);
				client.State = ChatClientState.Active;
				return true;
			}
		}

		public static bool TryRenameClient(IChatClient client, string newUsername, out string oldUsername)
		{
			oldUsername = client?.Username;
			if (client == null || !client.IsActive || string.IsNullOrWhiteSpace(newUsername) || IsReservedUsername(newUsername))
			{
				return false;
			}

			lock (clientsLock)
			{
				foreach (IChatClient existing in clients.Values)
				{
					if (!ReferenceEquals(existing, client) &&
					    existing.IsActive &&
					    string.Equals(existing.Username, newUsername, StringComparison.OrdinalIgnoreCase))
					{
						return false;
					}
				}

				oldUsername = client.Username;
				client.Username = newUsername;
				client.Prefs.SetAlias(newUsername);
				return true;
			}
		}

		public static IChatClient UpgradeOnlineUserToAdmin(string username)
		{
			lock (clientsLock)
			{
				foreach (IChatClient client in clients.Values)
				{
					if (client.IsActive &&
					    client.Role == UserRole.User &&
					    string.Equals(client.Username, username, StringComparison.OrdinalIgnoreCase))
					{
						client.Role = UserRole.Admin;
						return client;
					}
				}
				return null;
			}
		}

		public static bool TryCreateChannel(
			IChatClient creator,
			string channelName,
			out int channelNumber,
			out int oldChannelNumber,
			out string oldChannelName,
			out bool noFreeSlot,
			out bool nameExists,
			out ChannelOpPromotion? promotedOldChannelOp)
		{
			channelNumber = 0;
			oldChannelNumber = 0;
			oldChannelName = "Lobby";
			noFreeSlot = false;
			nameExists = false;
			promotedOldChannelOp = null;

			lock (clientsLock)
			{
				// Lobby is always reserved as channel 0
				if (string.Equals(channelName, "Lobby", StringComparison.OrdinalIgnoreCase))
				{
					nameExists = true;
					return false;
				}

				string normalizedCandidate = NormalizeChannelNameForLookup(channelName);
				foreach (IChatClient client in clients.Values)
				{
					string existingName = client.Prefs.GetChannelName();
					if (string.Equals(existingName, channelName, StringComparison.OrdinalIgnoreCase) ||
					    string.Equals(NormalizeChannelNameForLookup(existingName), normalizedCandidate, StringComparison.OrdinalIgnoreCase))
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

				oldChannelNumber = creator.Prefs.GetChannelNumber();
				oldChannelName = creator.Prefs.GetChannelName();
				promotedOldChannelOp = TransferChannelOpLocked(creator);

				creator.Prefs.SetChannelnumber(channelNumber);
				creator.Prefs.SetChannelName(channelName);
				creator.Prefs.SetChannelOp(true);
				creator.Prefs.SetChannelPassword("");
				return true;
			}
		}

		public static bool TrySwitchChannel(
			IChatClient client,
			int targetChannelNumber,
			string suppliedPassword,
			out string targetChannelName,
			out int oldChannelNumber,
			out string oldChannelName,
			out string errorMessage,
			out ChannelOpPromotion? promotedOldChannelOp)
		{
			targetChannelName = "";
			oldChannelNumber = 0;
			oldChannelName = "Lobby";
			errorMessage = null;
			promotedOldChannelOp = null;

			lock (clientsLock)
			{
				oldChannelNumber = client.Prefs.GetChannelNumber();
				oldChannelName = client.Prefs.GetChannelName();

				if (targetChannelNumber == oldChannelNumber)
				{
					errorMessage = string.Format("--- You are already on channel '({0}) {1}'! ---\r\n",
						targetChannelNumber, GetChannelNameLocked(targetChannelNumber));
					return false;
				}

				if (targetChannelNumber == 0)
				{
					promotedOldChannelOp = TransferChannelOpLocked(client);
					targetChannelName = "Lobby";
					client.Prefs.SetChannelName(targetChannelName);
					client.Prefs.SetChannelOp(false);
					client.Prefs.SetChannelnumber(0);
					client.Prefs.SetChannelPassword("");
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

				client.Prefs.SetChannelOp(false);
				client.Prefs.SetChannelPassword("");
				client.Prefs.SetChannelName(targetChannelName);
				client.Prefs.SetChannelnumber(targetChannelNumber);
				return true;
			}
		}

		public static bool TryDropUserFromChannel(
			IChatClient requester,
			int targetSlot,
			out IChatClient target,
			out int oldChannelNumber,
			out string oldChannelName,
			out string errorMessage,
			out ChannelOpPromotion? promotedChannelOp)
		{
			target = null;
			oldChannelNumber = 0;
			oldChannelName = "Lobby";
			errorMessage = null;
			promotedChannelOp = null;

			lock (clientsLock)
			{
				if (!requester.Prefs.IsChannelOP())
				{
					errorMessage = "--- You do not own this channel ---\r\n";
					return false;
				}

				if (targetSlot <= 0 || !clients.TryGetValue(targetSlot, out target) || !target.IsActive)
				{
					target = null;
					errorMessage = "--- Sorry, user cannot be found ---\r\n";
					return false;
				}

				if (target.Prefs.GetChannelNumber() != requester.Prefs.GetChannelNumber())
				{
					errorMessage = string.Format("--- User ({0}) {1} is not on your channel ---\r\n", targetSlot, target.Username);
					target = null;
					return false;
				}

				oldChannelNumber = target.Prefs.GetChannelNumber();
				oldChannelName = target.Prefs.GetChannelName();

				if (ReferenceEquals(target, requester))
				{
					promotedChannelOp = TransferChannelOpLocked(requester);
				}

				target.Prefs.SetChannelName("Lobby");
				target.Prefs.SetChannelnumber(0);
				target.Prefs.SetChannelOp(false);
				target.Prefs.SetChannelPassword("");
				return true;
			}
		}

		public static bool TryChangeChannelOp(
			IChatClient requester,
			int targetSlot,
			out IChatClient target,
			out int channelNumber,
			out string channelName,
			out string channelPassword,
			out string errorMessage)
		{
			target = null;
			channelNumber = 0;
			channelName = "Lobby";
			channelPassword = "";
			errorMessage = null;

			lock (clientsLock)
			{
				if (!requester.Prefs.IsChannelOP())
				{
					errorMessage = "--- You do not own this channel ---\r\n";
					return false;
				}

				if (targetSlot == requester.SlotNumber)
				{
					errorMessage = "--- You already own this channel ---\r\n";
					return false;
				}

				if (targetSlot <= 0 || !clients.TryGetValue(targetSlot, out target) || !target.IsActive)
				{
					target = null;
					errorMessage = "--- Sorry, user cannot be found ---\r\n";
					return false;
				}

				if (target.Prefs.GetChannelNumber() != requester.Prefs.GetChannelNumber())
				{
					errorMessage = string.Format("--- User ({0}) {1} is not on your channel ---\r\n", targetSlot, target.Username);
					target = null;
					return false;
				}

				channelNumber = requester.Prefs.GetChannelNumber();
				channelName = requester.Prefs.GetChannelName();
				channelPassword = requester.Prefs.GetChannelPassword();
				requester.Prefs.SetChannelOp(false);
				requester.Prefs.SetChannelPassword("");
				target.Prefs.SetChannelOp(true);
				target.Prefs.SetChannelPassword(channelPassword);
				return true;
			}
		}

		public static bool TrySetChannelPassword(
			IChatClient requester,
			string newPassword,
			out int channelNumber,
			out string channelName,
			out string errorMessage)
		{
			channelNumber = 0;
			channelName = "Lobby";
			errorMessage = null;

			lock (clientsLock)
			{
				if (!requester.Prefs.IsChannelOP())
				{
					errorMessage = "--- You do not own this channel ---\r\n";
					return false;
				}

				channelNumber = requester.Prefs.GetChannelNumber();
				channelName = requester.Prefs.GetChannelName();
				requester.Prefs.SetChannelPassword(newPassword ?? "");
				return true;
			}
		}

		// Structured event dispatchers (never called under clientsLock)

		public static void BroadcastChannelMessage(
			IChatClient sender,
			int channelNumber,
			string channelName,
			string verb,
			string message,
			bool isAction = false)
		{
			List<IChatClient> members = GetChannelMembersSnapshot(channelNumber);
			foreach (IChatClient client in members)
			{
				client.OnChannelMessage(sender, channelNumber, channelName, verb, message, isAction);
			}
		}

		public static void SendWhisper(IChatClient sender, IChatClient target, string verb, string message)
		{
			if (sender == null || target == null)
			{
				return;
			}

			target.OnWhisperReceived(sender, verb, message);
			sender.OnWhisperSent(target, message);
		}

		public static void BroadcastUserJoinedChat(IChatClient joinedUser)
		{
			List<IChatClient> snapshot = GetClientSnapshot();
			foreach (IChatClient client in snapshot)
			{
				if (client.IsActive)
				{
					client.OnUserJoinedChat(joinedUser);
				}
			}
		}

		public static void BroadcastUserLeftChat(IChatClient leftUser, string reason, bool isNormalExit)
		{
			List<IChatClient> snapshot = GetClientSnapshot();
			foreach (IChatClient client in snapshot)
			{
				if (client.IsActive)
				{
					client.OnUserLeftChat(leftUser, reason, isNormalExit);
				}
			}
		}

		public static void BroadcastUserDroppedByAdmin(IChatClient droppedUser, IChatClient admin)
		{
			List<IChatClient> snapshot = GetClientSnapshot();
			foreach (IChatClient client in snapshot)
			{
				if (client.IsActive)
				{
					client.OnUserDroppedByAdmin(droppedUser, admin);
				}
			}
		}

		public static void BroadcastChannelCreated(
			IChatClient creator,
			int oldChannelNumber,
			string oldChannelName,
			int newChannelNumber,
			string newChannelName)
		{
			List<IChatClient> snapshot = GetClientSnapshot();
			foreach (IChatClient client in snapshot)
			{
				if (client.IsActive)
				{
					client.OnChannelCreated(creator, oldChannelNumber, oldChannelName, newChannelNumber, newChannelName);
				}
			}
		}

		public static void BroadcastUserSwitchedChannel(
			IChatClient user,
			int oldChannelNumber,
			string oldChannelName,
			int newChannelNumber,
			string newChannelName)
		{
			List<IChatClient> snapshot = GetClientSnapshot();
			foreach (IChatClient client in snapshot)
			{
				if (client.IsActive)
				{
					client.OnUserSwitchedChannel(user, oldChannelNumber, oldChannelName, newChannelNumber, newChannelName);
				}
			}
		}

		public static void BroadcastUserDroppedFromChannel(
			IChatClient operatorUser,
			IChatClient droppedUser,
			int oldChannelNumber,
			string oldChannelName)
		{
			List<IChatClient> snapshot = GetClientSnapshot();
			foreach (IChatClient client in snapshot)
			{
				if (client.IsActive)
				{
					client.OnUserDroppedFromChannel(operatorUser, droppedUser, oldChannelNumber, oldChannelName);
				}
			}
		}

		public static void BroadcastChannelOpChanged(
			IChatClient previousOp,
			IChatClient newOp,
			int channelNumber,
			string channelName,
			string channelPassword,
			bool previousOpLeft)
		{
			if (newOp == null)
			{
				return;
			}

			List<IChatClient> snapshot = GetClientSnapshot();
			foreach (IChatClient client in snapshot)
			{
				if (client.IsActive)
				{
					client.OnChannelOpChanged(previousOp, newOp, channelNumber, channelName, channelPassword, previousOpLeft);
				}
			}
		}

		public static void NotifyPromotedOp(ChannelOpPromotion? promotion)
		{
			if (!promotion.HasValue)
			{
				return;
			}

			ChannelOpPromotion p = promotion.Value;
			BroadcastChannelOpChanged(p.PreviousOp, p.NewOp, p.ChannelNumber, p.ChannelName, p.ChannelPassword, previousOpLeft: true);
		}

		public static void BroadcastChannelPasswordChanged(
			IChatClient operatorUser,
			int channelNumber,
			string channelName,
			bool isProtected)
		{
			List<IChatClient> snapshot = GetClientSnapshot();
			foreach (IChatClient client in snapshot)
			{
				if (client.IsActive)
				{
					client.OnChannelPasswordChanged(operatorUser, channelNumber, channelName, isProtected);
				}
			}
		}

		public static void BroadcastUserPromotedToAdmin(IChatClient promotedUser)
		{
			List<IChatClient> snapshot = GetClientSnapshot();
			foreach (IChatClient client in snapshot)
			{
				if (client.IsActive)
				{
					client.OnUserPromotedToAdmin(promotedUser);
				}
			}
		}

		public static void BroadcastUserRoleChanged(IChatClient user)
		{
			if (user == null)
			{
				return;
			}

			List<IChatClient> snapshot = GetClientSnapshot();
			foreach (IChatClient client in snapshot)
			{
				if (client.IsActive)
				{
					client.OnUserRoleChanged(user);
				}
			}
		}

		public static void BroadcastUserRenamed(IChatClient renamedUser, string oldUsername, string newUsername)
		{
			List<IChatClient> snapshot = GetClientSnapshot();
			foreach (IChatClient client in snapshot)
			{
				if (client.IsActive)
				{
					client.OnUserRenamed(renamedUser, oldUsername, newUsername);
				}
			}
		}

		public static int FindFreeSlot()
		{
			lock (clientsLock)
			{
				return FindFreeSlotLocked();
			}
		}

		public static IChatClient GetClientById(int id)
		{
			lock (clientsLock)
			{
				return clients.TryGetValue(id, out IChatClient client) ? client : null;
			}
		}

		public static IChatClient GetClientByName(string username)
		{
			if (string.IsNullOrWhiteSpace(username))
			{
				return null;
			}

			lock (clientsLock)
			{
				foreach (IChatClient client in clients.Values)
				{
					if (client.IsActive &&
					    string.Equals(client.Username, username, StringComparison.OrdinalIgnoreCase))
					{
						return client;
					}
				}
				return null;
			}
		}

		private static int FindFreeSlotLocked()
		{
			int slotNumber = 1;
			while (clients.ContainsKey(slotNumber) && slotNumber < 1000)
			{
				slotNumber++;
			}
			if (slotNumber >= 1000)
			{
				throw new ServerFullException();
			}
			return slotNumber;
		}

		private static string NormalizeChannelNameForLookup(string name)
		{
			return string.IsNullOrEmpty(name) ? "" : name.Trim().Replace(' ', '_');
		}

		private static bool IsChannelNumberUsedLocked(int channelNumber)
		{
			foreach (IChatClient client in clients.Values)
			{
				if (client.Prefs.GetChannelNumber() == channelNumber)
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

			foreach (IChatClient client in clients.Values)
			{
				if (client.Prefs.GetChannelNumber() == channelNumber)
				{
					return client.Prefs.GetChannelName();
				}
			}
			return "";
		}

		private static string GetChannelPasswordLocked(int channelNumber)
		{
			foreach (IChatClient client in clients.Values)
			{
				if (client.Prefs.GetChannelNumber() == channelNumber &&
				    client.Prefs.IsChannelOP())
				{
					return client.Prefs.GetChannelPassword();
				}
			}
			return "";
		}

		private static ChannelOpPromotion? TransferChannelOpLocked(IChatClient leavingOp)
		{
			if (leavingOp == null || !leavingOp.Prefs.IsChannelOP())
			{
				return null;
			}

			int oldChannel = leavingOp.Prefs.GetChannelNumber();
			string oldChannelName = leavingOp.Prefs.GetChannelName();
			if (oldChannel == 0)
			{
				leavingOp.Prefs.SetChannelOp(false);
				leavingOp.Prefs.SetChannelPassword("");
				return null;
			}

			string oldPassword = leavingOp.Prefs.GetChannelPassword();
			leavingOp.Prefs.SetChannelOp(false);
			leavingOp.Prefs.SetChannelPassword("");

			IChatClient replacement = null;
			foreach (IChatClient candidate in clients.Values)
			{
				if (!ReferenceEquals(candidate, leavingOp) &&
				    candidate.IsActive &&
				    candidate.Prefs.GetChannelNumber() == oldChannel)
				{
					if (replacement == null || candidate.SlotNumber < replacement.SlotNumber)
					{
						replacement = candidate;
					}
				}
			}

			if (replacement != null)
			{
				replacement.Prefs.SetChannelOp(true);
				replacement.Prefs.SetChannelPassword(oldPassword);
				return new ChannelOpPromotion(leavingOp, replacement, oldChannel, oldChannelName, oldPassword);
			}

			return null;
		}
	}
}
