using System;
using System.Collections.Generic;
using System.Text;

namespace chat
{
	public class ChatCommands
	{
		private MessageItem item;
		private string commandArg = string.Empty;

		public ChatCommands()
		{
		}

		public bool ProcessCommand(MessageItem item)
		{
			this.item = item;

			string raw = item.message;
			if (string.IsNullOrEmpty(raw) || raw.Length < 2 || raw[0] != '.')
			{
				return false;
			}

			int spaceIndex = raw.IndexOf(' ');
			string command = (spaceIndex == -1
				? raw.Substring(1)
				: raw.Substring(1, spaceIndex - 1)).ToLowerInvariant();
			this.commandArg = spaceIndex == -1
				? string.Empty
				: raw.Substring(spaceIndex + 1);

			if (command.Length == 1)
			{
				return ProcessSingleCharCommand(command[0]);
			}

			if (command.Length == 2)
			{
				return ProcessDoubleCharCommand(command);
			}

			return false;
		}

		private bool ProcessSingleCharCommand(char singleCharCommand)
		{
			switch (singleCharCommand)
			{
				case 'h': // help
					if (!string.IsNullOrWhiteSpace(commandArg)) return false;
					this.SendChatHelp();
					return true;

				case 't': // show/hide timestamp
					if (!string.IsNullOrWhiteSpace(commandArg)) return false;
					this.SwitchOnOffTimestampPrefix();
					return true;

				case 's': // user list
					if (!string.IsNullOrWhiteSpace(commandArg)) return false;
					this.SendUserListInChat();
					return true;

				case 'x': // exit chat
					if (!string.IsNullOrWhiteSpace(commandArg)) return false;
					this.ExitChat();
					return true;

				case 'c': // switch channel
					this.SwitchToChannel();
					return true;

				case 'p': // set channel password
					this.SetChannelPassword();
					return true;

				default:
					return false;
			}
		}

		private bool ProcessDoubleCharCommand(string dualCharCommand)
		{
			switch (dualCharCommand)
			{
				case "ns": // change say text
					this.SetSayText();
					return true;

				case "nw": // change whisper text
					this.SetWhisperText();
					return true;

				case "cw": // change whisper color
					this.SetWhisperHighlightColor();
					return true;

				case "ac": // show ansi colors
					this.SendAnsiColors();
					return true;

				case "li": // login
					this.Login();
					return true;

				case "re": // register
					this.Register();
					return true;

				case "hc": // channel help
					this.SendChannelHelp();
					return true;

				case "cr": // create channel
					this.CreateChannel();
					return true;

				case "co": // toggle whisper highlighting
					this.SwitchOnOfColorWhispertext();
					return true;

				case "ad": // grant admin
					this.GrantAdmin();
					return true;

				case "du": // drop user from server
					this.DropUser();
					return true;

				case "in": // invite user to channel
					this.InviteUserToOwnChannel();
					return true;

				case "sx": // user list alias
					this.SendUserListInChat();
					return true;

				case "dc": // drop user from channel
					this.DropUserFromChannel();
					return true;

				case "cm": // change channel op
					this.ChangeChannelOp();
					return true;

				case "un": // remove channel password
					this.RemoveChannelPassword();
					return true;

				default:
					return false;
			}
		}

		private void DropUser()
		{
			if (item.client.Role != UserRole.Admin)
			{
				item.client.SendLineToUser("ERROR: Admin permissions required.");
				return;
			}

			if (!int.TryParse(commandArg.Trim(), out int number) || number < 1)
			{
				item.client.SendLineToUser("ERROR: invalid usernumber");
				return;
			}

			IChatClient target = Server.GetClientById(number);
			if (target == null)
			{
				item.client.SendLineToUser("ERROR: no such user.");
				return;
			}

			target.OnUserDroppedByAdmin(target, item.client);
			Server.RemoveMe(target, out ChannelOpPromotion? promotedOp);
			target.Disconnect("dropped by " + item.client.FormattedUser);
			Server.BroadcastUserDroppedByAdmin(target, item.client);
			Server.NotifyPromotedOp(promotedOp);
		}

		private void GrantAdmin()
		{
			if (item.client.Role != UserRole.Admin)
			{
				item.client.SendLineToUser("ERROR: Admin permissions required.");
				return;
			}

			string username = commandArg.Trim();
			if (username.Length < 3)
			{
				item.client.SendLineToUser("ERROR: username (too short)");
				return;
			}

			UserDB.DataStructure dbuser = UserDB.GetInstance().FindByName(username.ToLowerInvariant());
			if (dbuser == null)
			{
				item.client.SendLineToUser("ERROR: No such user");
				return;
			}

			if (!UserDB.GetInstance().SetAdmin(dbuser.id))
			{
				item.client.SendLineToUser("ERROR: Failed to grant admin permission.");
				return;
			}

			item.client.SendLineToUser(string.Format("Admin permission granted to user {0} ({1})", dbuser.id, dbuser.username));

			IChatClient onlineUser = Server.UpgradeOnlineUserToAdmin(dbuser.username);
			if (onlineUser != null)
			{
				Server.BroadcastUserPromotedToAdmin(onlineUser);
			}
		}

		// login user
		private void Login()
		{
			if (item.client.Role != UserRole.Guest)
			{
				item.client.SendLineToUser("ERROR: Already logged in");
				return;
			}

			string password = commandArg.Trim();
			if (password.Length < 3)
			{
				item.client.SendLineToUser("ERROR: Invalid password (too short)");
				return;
			}

			UserDB.DataStructure dbuser = UserDB.GetInstance().FindByName(item.client.username.ToLowerInvariant());
			if (dbuser == null)
			{
				item.client.SendLineToUser("ERROR: Unknown user. Please register first.");
				return;
			}

			if (!UserDB.VerifyPassword(password, dbuser.password))
			{
				item.client.SendLineToUser("ERROR: Wrong password.");
				return;
			}

			item.client.Role = (dbuser.admin || dbuser.id == 1)
				? UserRole.Admin
				: UserRole.User;

			if (item.client.Role == UserRole.Admin)
			{
				Server.BroadcastUserPromotedToAdmin(item.client);
			}
			else
			{
				item.client.SendLineToUser("Logged in as " + item.client.Role.ToString().ToUpperInvariant());
			}
		}

		private void Register()
		{
			if (item.client.Role != UserRole.Guest)
			{
				item.client.SendLineToUser("ERROR: You are already logged in.");
				return;
			}

			string password = commandArg.Trim();
			if (password.Length < 3)
			{
				item.client.SendLineToUser("ERROR: Invalid password (too short)");
				return;
			}

			string normalizedUsername = item.client.username.ToLowerInvariant();
			UserDB.DataStructure existing = UserDB.GetInstance().FindByName(normalizedUsername);
			if (existing != null)
			{
				item.client.SendLineToUser("ERROR: User already registered. Please Login.");
				return;
			}

			UserDB.DataStructure dbuser = new UserDB.DataStructure()
			{
				username = normalizedUsername,
				password = UserDB.HashPassword(password),
				admin = false
			};

			if (UserDB.GetInstance().StoreUser(dbuser))
			{
				if (dbuser.id == 1)
				{
					UserDB.GetInstance().SetAdmin(dbuser.id);
					item.client.Role = UserRole.Admin;
					item.client.SendLineToUser("User created. Granting admin permissions (first registered user).");
					Server.BroadcastUserPromotedToAdmin(item.client);
				}
				else
				{
					item.client.Role = UserRole.User;
					item.client.SendLineToUser("User created. Granting user permissions.");
				}
			}
			else
			{
				item.client.SendLineToUser("ERROR creating user sorry.");
			}
		}

		// sends help to user
		private void SendChatHelp()
		{
			item.client.SendLineToUser("Help:");
			item.client.SendLineToUser(".s              show list of users online.");
			item.client.SendLineToUser(".h              show this help");
			item.client.SendLineToUser(".hc             show channel help");
			item.client.SendLineToUser(".x              exit chat");
			item.client.SendLineToUser(".co             turn whisper highlighting on/off (default on)");
			item.client.SendLineToUser(".li <passwd>    login as user");
			item.client.SendLineToUser(".re <passwd>    register as user with <password>");
			item.client.SendLineToUser(".ns [text]      set verb to [text] (default 'says')");
			item.client.SendLineToUser(".nw [text]      set whisper verb to [text] (default 'whispers')");
			item.client.SendLineToUser(".t              shows current time before each line");
			item.client.SendLineToUser(".ac             shows color table (ansi)");
			item.client.SendLineToUser(".cw [color]     changes whisper color according to '.ac' color table");
			item.client.SendLineToUser("!<no> <msg>     whisper to user");
			item.client.SendLineToUser("<no>[TAB]       replace <no> with username");
			item.client.SendLineToUser(".c <no>,[pw]    change to channel <no> with password, if protected");
			item.client.SendLineToUser(".cr [text]      create channel with name [text] (max. length 30)");
			item.client.SendLineToUser(".in [userid]    sends invitation to user incl. password (channel OP only)");
			item.client.SendLineToUser(".dc [userid]    drops user back to lobby (channel OP only)");
			item.client.SendLineToUser(".p  [text]      sets password to channel");
			item.client.SendLineToUser(".un             unprotects channel. All users can enter now without password");
			item.client.SendLineToUser(".cm [userid]    give channel OP rights to another user");

			if (item.client.Role == UserRole.Admin)
			{
				item.client.SendLineToUser(" ");
				item.client.SendLineToUser("Admin functions:");
				item.client.SendLineToUser(".ad <username>  grant admin permissions to username");
				item.client.SendLineToUser(".du <number>    drop user from chat");
			}
		}

		private void SendChannelHelp()
		{
			item.client.SendLineToUser("Channel commands:");
			item.client.SendLineToUser(".c <no>,[pw]    change to channel <no> (0 = Lobby) with password if protected");
			item.client.SendLineToUser(".cr <name>      create channel with <name> (max. length 30, registered users)");
			item.client.SendLineToUser(".in <userid>    invite user to your channel incl. password (channel OP only)");
			item.client.SendLineToUser(".dc <userid>    drop user back to Lobby (channel OP only)");
			item.client.SendLineToUser(".p <password>   set channel password (channel OP only)");
			item.client.SendLineToUser(".un             remove channel password (channel OP only)");
			item.client.SendLineToUser(".cm <userid>    transfer channel OP rights to another user in your channel");
		}

		private void CreateChannel()
		{
			if (item.client.Role == UserRole.Guest)
			{
				item.client.SendLineToUser("Please login or register first.");
				return;
			}

			string channelName = commandArg.Trim();
			if (channelName.Length == 0)
			{
				item.client.SendLineToUser("Please specify a channel name. Usage: '.cr <channel name>'");
				return;
			}

			const int maxLength = 30;
			string maxLengthReached = "";
			if (channelName.Length > maxLength)
			{
				channelName = channelName.Substring(0, maxLength);
				maxLengthReached = string.Format(" (truncated to {0} chars)", maxLength);
			}

			if (!Server.TryCreateChannel(
				item.client,
				channelName,
				out int channelNumber,
				out int oldChannelNumber,
				out string oldChannelName,
				out bool noFreeSlot,
				out bool nameExists,
				out ChannelOpPromotion? promotedOldOp))
			{
				if (noFreeSlot)
				{
					item.client.SendToUser("We're sorry. No free channel available. Please join another channel or try again later.\r\n");
				}
				else if (nameExists)
				{
					item.client.SendToUser("---- Channel name already existent. Please try another name. ----\r\n");
				}
				return;
			}

			if (maxLengthReached.Length > 0)
			{
				item.client.SendLineToUser(string.Format("Channel name set to '{0}'{1}.", channelName, maxLengthReached));
			}

			Server.BroadcastChannelCreated(item.client, oldChannelNumber, oldChannelName, channelNumber, channelName);
			Server.NotifyPromotedOp(promotedOldOp);
		}

		// jumps into channel
		private void SwitchToChannel()
		{
			if (item.client.Role == UserRole.Guest)
			{
				item.client.SendLineToUser("Please login or register first.");
				return;
			}

			string rawArgs = commandArg.Trim();
			if (rawArgs.Length == 0)
			{
				item.client.SendToUser("No channel number given. Please use '.c <channelNo>,[password if required]'\r\n");
				return;
			}

			string[] pieces = rawArgs.Split(',', 2);
			if (pieces.Length < 1 || !int.TryParse(pieces[0].Trim(), out int channelNumber) || channelNumber < 0)
			{
				item.client.SendToUser("Invalid channel number. Please use '.c <channelNo>,[password if required]'\r\n");
				return;
			}

			string channelPassword = pieces.Length == 2 ? pieces[1].Trim() : "";

			if (!Server.TrySwitchChannel(
				item.client,
				channelNumber,
				channelPassword,
				out string targetChannelName,
				out int oldChannelNumber,
				out string oldChannelName,
				out string errorMessage,
				out ChannelOpPromotion? promotedOldOp))
			{
				item.client.SendToUser(errorMessage);
				return;
			}

			Server.BroadcastUserSwitchedChannel(item.client, oldChannelNumber, oldChannelName, channelNumber, targetChannelName);
			Server.NotifyPromotedOp(promotedOldOp);
		}

		// set channel password
		private void SetChannelPassword()
		{
			string channelPassword = commandArg.Trim();
			if (!item.client.userPrefs.IsChannelOP())
			{
				item.client.SendToUser("--- You do not own this channel ---\r\n");
				return;
			}

			if (channelPassword.Length == 0)
			{
				item.client.SendToUser("Cannot set empty password to channel. Please try '.p [yourpassword]'.\r\n");
				return;
			}

			if (!Server.TrySetChannelPassword(item.client, channelPassword, out int channelNumber, out string channelName, out string errorMessage))
			{
				item.client.SendToUser(errorMessage);
				return;
			}

			item.client.SendToUser(string.Format("--- Password set to '{0}' ---\r\n", channelPassword));
			Server.BroadcastChannelPasswordChanged(item.client, channelNumber, channelName, isProtected: true);
		}

		// remove channel password
		private void RemoveChannelPassword()
		{
			if (!Server.TrySetChannelPassword(item.client, "", out int channelNumber, out string channelName, out string errorMessage))
			{
				item.client.SendToUser(errorMessage);
				return;
			}

			item.client.SendToUser("--- Channel protection removed. Password is no longer required ---\r\n");
			Server.BroadcastChannelPasswordChanged(item.client, channelNumber, channelName, isProtected: false);
		}

		// invite user
		private void InviteUserToOwnChannel()
		{
			if (!item.client.userPrefs.IsChannelOP())
			{
				item.client.SendToUser("--- You do not own this channel ---\r\n");
				return;
			}

			if (!int.TryParse(commandArg.Trim(), out int slotNumber) || slotNumber <= 0)
			{
				item.client.SendToUser("--- Sorry, user cannot be found ---\r\n");
				return;
			}

			if (slotNumber == item.client.slotNumber)
			{
				item.client.SendToUser("--- So lonely that you try to invite yourself? ---\r\n");
				return;
			}

			IChatClient target = Server.GetClientById(slotNumber);
			if (target == null || !target.IsActive)
			{
				item.client.SendToUser("--- Sorry, user cannot be found ---\r\n");
				return;
			}

			if (target.Prefs.GetChannelNumber() == item.client.userPrefs.GetChannelNumber())
			{
				item.client.SendToUser(string.Format("--- User ({0}) {1} is already on your channel! ---\r\n",
					slotNumber, target.Username.ToUpperInvariant()));
				return;
			}

			target.OnChannelInvite(
				item.client,
				item.client.userPrefs.GetChannelNumber(),
				item.client.userPrefs.GetChannelName(),
				item.client.userPrefs.GetChannelPassword());
			item.client.SendToUser("--- User invited ---\r\n");
		}

		// Drops a user back to the lobby. ChannelOP only
		private void DropUserFromChannel()
		{
			if (!item.client.userPrefs.IsChannelOP())
			{
				item.client.SendToUser("--- You do not own this channel ---\r\n");
				return;
			}

			if (!int.TryParse(commandArg.Trim(), out int slotNumber) || slotNumber <= 0)
			{
				item.client.SendToUser("--- Sorry, user cannot be found ---\r\n");
				return;
			}

			if (!Server.TryDropUserFromChannel(
				item.client,
				slotNumber,
				out IChatClient target,
				out int oldChannelNumber,
				out string oldChannelName,
				out string errorMessage,
				out ChannelOpPromotion? promotedOp))
			{
				item.client.SendToUser(errorMessage);
				return;
			}

			Server.BroadcastUserDroppedFromChannel(item.client, target, oldChannelNumber, oldChannelName);
			Server.NotifyPromotedOp(promotedOp);
		}

		// change channel operator to slotNumber
		private void ChangeChannelOp()
		{
			if (!item.client.userPrefs.IsChannelOP())
			{
				item.client.SendToUser("--- You do not own this channel ---\r\n");
				return;
			}

			if (!int.TryParse(commandArg.Trim(), out int slotNumber) || slotNumber <= 0)
			{
				item.client.SendToUser("--- Sorry, user cannot be found ---\r\n");
				return;
			}

			if (!Server.TryChangeChannelOp(
				item.client,
				slotNumber,
				out IChatClient target,
				out int channelNumber,
				out string channelName,
				out string channelPassword,
				out string errorMessage))
			{
				item.client.SendToUser(errorMessage);
				return;
			}

			Server.BroadcastChannelOpChanged(item.client, target, channelNumber, channelName, channelPassword, previousOpLeft: false);
			item.client.SendToUser(string.Format("--- Channel operator status moved to User ({0}) {1} ---\r\n",
				target.SlotNumber, target.Username));
		}

		// show users in chat
		private void SendUserListInChat()
		{
			List<IChatClient> clients = Server.GetClientSnapshot();
			clients.Sort((a, b) => a.SlotNumber.CompareTo(b.SlotNumber));

			StringBuilder sb = new StringBuilder();
			sb.Append("\r\n");
			sb.Append(" No Name                 | CNo Channelname      | Nickname             | Flags\r\n");
			sb.Append("-------------------------+----------------------+----------------------+-------\r\n");

			foreach (IChatClient client in clients)
			{
				if (client.IsActive)
				{
					sb.Append(this.GetFormattedSlotNumber(client.SlotNumber));
					sb.Append(this.GetFormattedUserName(client.Username));
					sb.Append("| ");
					sb.Append(this.GetFormattedUserlistElement(client.Prefs.GetChannelNumber().ToString(), 3));
					sb.Append(this.GetFormattedUserlistElement(client.Prefs.GetChannelName(), 16));
					sb.Append("| ");
					sb.Append(this.GetFormattedUserAlias(client.Prefs.GetAlias()));
					sb.Append("| ");
					sb.Append(client.Role.ToString().ToUpperInvariant().Substring(0, 1));
					sb.AppendFormat("{0}\r\n", client.Prefs.GetUserFlags());
				}
			}

			sb.Append("-------------------------+----------------------+----------------------+-------\r\n");
			sb.Append("A = Admin | U = User | G = Guest | O = ChannelOP | P = Channel protected\r\n");

			item.client.SendToUser(sb.ToString());
		}

		// exit from chat
		private void ExitChat()
		{
			item.client.SendToUser("Good Bye\r\n");
			Server.RemoveMe(item.client, out ChannelOpPromotion? promotedOp);
			item.client.Disconnect("normal exit");
			Server.BroadcastUserLeftChat(item.client, "normal exit", isNormalExit: true);
			Server.NotifyPromotedOp(promotedOp);
		}

		// switch on/off colored whispertext
		private void SwitchOnOfColorWhispertext()
		{
			if (item.client.userPrefs.IsWhisperHighlighting())
			{
				item.client.userPrefs.setWhisperHighlighting(false);
				item.client.SendToUser("Whisper highlighting off\r\n");
			}
			else
			{
				item.client.userPrefs.setWhisperHighlighting(true);
				item.client.SendToUser("Whisper highlighting on\r\n");
				item.client.SendLineToUserHighlight("Whisper messages are now highlighted.");
			}
		}

		// switch on/off timestamp prefix
		private void SwitchOnOffTimestampPrefix()
		{
			item.client.userShowTimestamp = !item.client.userShowTimestamp;
			item.client.SendToUser(string.Format("time stamp {0}\r\n", item.client.userShowTimestamp ? "activated" : "disabled"));
		}

		// change 'says' text
		private void SetSayText()
		{
			const int maxLength = 20;
			string newSayText = commandArg.Trim();

			if (newSayText.Length == 0)
			{
				item.client.SendToUser("Usage: .ns <verb> (e.g. '.ns shouts')\r\n");
				return;
			}

			string maxLengthReached = "";
			if (newSayText.Length > maxLength)
			{
				newSayText = newSayText.Substring(0, maxLength);
				maxLengthReached = string.Format(" (truncated to {0} chars)", maxLength);
			}

			item.client.userPrefs.SetSayText(newSayText);
			item.client.SendToUser(string.Format("Normal verb set to '{0}'{1}.\r\n", newSayText, maxLengthReached));
		}

		// change 'whisper' text
		private void SetWhisperText()
		{
			const int maxLength = 20;
			string newWhisperText = commandArg.Trim();

			if (newWhisperText.Length == 0)
			{
				item.client.SendToUser("Usage: .nw <verb> (e.g. '.nw mutters')\r\n");
				return;
			}

			string maxLengthReached = "";
			if (newWhisperText.Length > maxLength)
			{
				newWhisperText = newWhisperText.Substring(0, maxLength);
				maxLengthReached = string.Format(" (truncated to {0} chars)", maxLength);
			}

			item.client.userPrefs.SetWhisperText(newWhisperText);
			item.client.SendToUser(string.Format("Whisper verb set to '{0}'{1}.\r\n", newWhisperText, maxLengthReached));
		}

		// show whisper ansi colors
		private void SendAnsiColors()
		{
			const string ansiEscapeChar = "\x1b[";
			StringBuilder sb = new StringBuilder();

			for (int darkBright = 0; darkBright <= 1; darkBright++)
			{
				for (int fgColor = 30; fgColor <= 37; fgColor++)
				{
					for (int bgColor = 40; bgColor <= 47; bgColor++)
					{
						sb.AppendFormat("{0}{1};{2};{3}m {1},{2},{3} {0}0m ", ansiEscapeChar, darkBright, bgColor, fgColor);
					}
					sb.Append("\r\n");
				}
			}

			item.client.SendToUser(sb.ToString());
		}

		// set whisper text/background color
		private void SetWhisperHighlightColor()
		{
			string newColors = commandArg.Trim();
			string[] pieces = newColors.Split(',');

			if (pieces.Length != 3)
			{
				item.client.SendToUser("Invalid parameters. Example: '.cw 1,44,37'\r\n");
				return;
			}

			if (!int.TryParse(pieces[0].Trim(), out int darkBright) || (darkBright != 0 && darkBright != 1))
			{
				item.client.SendToUser(string.Format("Could not set whisper color - invalid brightness. You tried: {0}\r\n", newColors));
				return;
			}

			if (!int.TryParse(pieces[1].Trim(), out int bgColor) || bgColor < 40 || bgColor > 47)
			{
				item.client.SendToUser(string.Format("Could not set whisper color - invalid background color. You tried: {0}\r\n", newColors));
				return;
			}

			if (!int.TryParse(pieces[2].Trim(), out int fgColor) || fgColor < 30 || fgColor > 37)
			{
				item.client.SendToUser(string.Format("Could not set whisper color - invalid foreground color. You tried: {0}\r\n", newColors));
				return;
			}

			string ansiSequence = string.Format("\x1b[{0};{1};{2}m", darkBright, bgColor, fgColor);
			item.client.userPrefs.SetWhisperHighlightingAnsi(ansiSequence);
			item.client.SendToUser(string.Format("{0}{1}{2}\r\n",
				item.client.userPrefs.GetWhisperHighlightingAnsi(),
				"Your whisper color has been set.",
				item.client.userPrefs.GetDefaultAnsi()));
		}

		private string GetFormattedSlotNumber(int slotNumber)
		{
			const int maxLength = 3;
			string slotText = slotNumber.ToString();
			return this.RepeatChar(" ", maxLength - slotText.Length) + slotText + " ";
		}

		private string GetFormattedUserName(string username)
		{
			return this.GetFormattedUserlistElement(username ?? "", 20);
		}

		private string GetFormattedUserAlias(string userAlias)
		{
			return this.GetFormattedUserlistElement(userAlias ?? "", 20);
		}

		private string GetFormattedUserlistElement(string element, int maxLength)
		{
			element = element ?? "";
			StringBuilder sb = new StringBuilder(maxLength + 1);

			if (element.Length <= maxLength)
			{
				sb.Append(element);
				sb.Append(this.RepeatChar(" ", maxLength - element.Length));
			}
			else
			{
				sb.Append(element.Substring(0, maxLength - 2));
				sb.Append("..");
			}

			sb.Append(" ");
			return sb.ToString();
		}

		private string RepeatChar(string source, int multiplier)
		{
			if (multiplier <= 0)
			{
				return "";
			}

			StringBuilder sb = new StringBuilder(multiplier * source.Length);
			for (int i = 0; i < multiplier; i++)
			{
				sb.Append(source);
			}
			return sb.ToString();
		}
	}
}
