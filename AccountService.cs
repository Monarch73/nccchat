using System;

namespace chat
{
	public static class AccountService
	{
		public static bool TryLogin(
			IChatClient client,
			string rawPassword,
			out UserRole assignedRole,
			out string errorMessage,
			Action<UserRole> onSuccessBeforeBroadcast = null)
		{
			assignedRole = client?.Role ?? UserRole.Guest;
			errorMessage = null;

			if (client == null || string.IsNullOrWhiteSpace(client.Username))
			{
				errorMessage = "ERROR: Not logged into chat.";
				return false;
			}

			if (client.Role != UserRole.Guest)
			{
				errorMessage = "ERROR: Already logged in";
				return false;
			}

			string password = (rawPassword ?? string.Empty).Trim();
			if (password.Length < 3)
			{
				errorMessage = "ERROR: Invalid password (too short)";
				return false;
			}

			UserDB.DataStructure dbuser = UserDB.GetInstance().FindByName(client.Username.ToLowerInvariant());
			if (dbuser == null)
			{
				errorMessage = "ERROR: Unknown user. Please register first.";
				return false;
			}

			if (!UserDB.VerifyPassword(password, dbuser.password))
			{
				errorMessage = "ERROR: Wrong password.";
				return false;
			}

			assignedRole = (dbuser.admin || dbuser.id == 1)
				? UserRole.Admin
				: UserRole.User;
			client.Role = assignedRole;

			onSuccessBeforeBroadcast?.Invoke(assignedRole);

			if (assignedRole == UserRole.Admin)
			{
				Server.BroadcastUserPromotedToAdmin(client);
			}
			else
			{
				Server.BroadcastUserRoleChanged(client);
			}

			return true;
		}

		public static bool TryRegister(
			IChatClient client,
			string rawPassword,
			out bool grantedAdmin,
			out string errorMessage,
			Action<bool> onSuccessBeforeBroadcast = null)
		{
			grantedAdmin = false;
			errorMessage = null;

			if (client == null || string.IsNullOrWhiteSpace(client.Username))
			{
				errorMessage = "ERROR: Not logged into chat.";
				return false;
			}

			if (client.Role != UserRole.Guest)
			{
				errorMessage = "ERROR: You are already logged in.";
				return false;
			}

			string password = (rawPassword ?? string.Empty).Trim();
			if (password.Length < 3)
			{
				errorMessage = "ERROR: Invalid password (too short)";
				return false;
			}

			string normalizedUsername = client.Username.ToLowerInvariant();
			UserDB.DataStructure existing = UserDB.GetInstance().FindByName(normalizedUsername);
			if (existing != null)
			{
				errorMessage = "ERROR: User already registered. Please Login.";
				return false;
			}

			UserDB.DataStructure dbuser = new UserDB.DataStructure()
			{
				username = normalizedUsername,
				password = UserDB.HashPassword(password),
				admin = false
			};

			if (!UserDB.GetInstance().StoreUser(dbuser))
			{
				errorMessage = "ERROR creating user sorry.";
				return false;
			}

			if (dbuser.id == 1)
			{
				UserDB.GetInstance().SetAdmin(dbuser.id);
				client.Role = UserRole.Admin;
				grantedAdmin = true;
				onSuccessBeforeBroadcast?.Invoke(true);
				Server.BroadcastUserPromotedToAdmin(client);
			}
			else
			{
				client.Role = UserRole.User;
				grantedAdmin = false;
				onSuccessBeforeBroadcast?.Invoke(false);
				Server.BroadcastUserRoleChanged(client);
			}

			return true;
		}

		public static bool TryGrantAdmin(
			IChatClient requester,
			string rawUsername,
			out int dbUserId,
			out string normalizedUsername,
			out string errorMessage,
			Action<int, string> onSuccessBeforeBroadcast = null)
		{
			dbUserId = 0;
			normalizedUsername = null;
			errorMessage = null;

			if (requester == null || requester.Role != UserRole.Admin)
			{
				errorMessage = "ERROR: Admin permissions required.";
				return false;
			}

			string username = (rawUsername ?? string.Empty).Trim();
			if (username.Length < 3)
			{
				errorMessage = "ERROR: username (too short)";
				return false;
			}

			UserDB.DataStructure dbuser = UserDB.GetInstance().FindByName(username.ToLowerInvariant());
			if (dbuser == null)
			{
				errorMessage = "ERROR: No such user";
				return false;
			}

			if (!UserDB.GetInstance().SetAdmin(dbuser.id))
			{
				errorMessage = "ERROR: Failed to grant admin permission.";
				return false;
			}

			dbUserId = dbuser.id;
			normalizedUsername = dbuser.username;
			onSuccessBeforeBroadcast?.Invoke(dbuser.id, dbuser.username);

			IChatClient onlineUser = Server.UpgradeOnlineUserToAdmin(dbuser.username);
			if (onlineUser != null)
			{
				Server.BroadcastUserPromotedToAdmin(onlineUser);
			}

			return true;
		}

		public static bool TryDropUser(IChatClient admin, IChatClient target, out string errorMessage)
		{
			errorMessage = null;

			if (admin == null || admin.Role != UserRole.Admin)
			{
				errorMessage = "ERROR: Admin permissions required.";
				return false;
			}

			if (target == null)
			{
				errorMessage = "ERROR: no such user.";
				return false;
			}

			target.OnUserDroppedByAdmin(target, admin);
			Server.RemoveMe(target, out ChannelOpPromotion? promotedOp);
			target.Disconnect("dropped by " + admin.FormattedUser);
			Server.BroadcastUserDroppedByAdmin(target, admin);
			Server.NotifyPromotedOp(promotedOp);
			return true;
		}
	}
}
