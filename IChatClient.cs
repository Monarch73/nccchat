using System;

namespace chat
{
	public enum ChatClientState
	{
		Connecting,
		Authenticating,
		Active
	}

	public enum UserRole
	{
		Guest,
		User,
		Admin
	}

	public readonly record struct ChannelInfo(
		int Number,
		string Name,
		int UserCount,
		bool HasPassword);

	public readonly record struct ChannelOpPromotion(
		IChatClient PreviousOp,
		IChatClient NewOp,
		int ChannelNumber,
		string ChannelName,
		string ChannelPassword);

	public interface IChatClient
	{
		int SlotNumber { get; }
		string Username { get; set; }
		string FormattedUser { get; }
		ChatClientState State { get; set; }
		UserRole Role { get; set; }
		UserPrefs Prefs { get; }
		bool IsActive { get; }

		bool HasIp(string ip);
		void Disconnect(string reason = null);

		// Structured event callbacks (never invoked while holding Server's client registry lock)
		void OnChannelMessage(IChatClient sender, int channelNumber, string channelName, string verb, string message, bool isAction = false);
		void OnWhisperReceived(IChatClient sender, string verb, string message);
		void OnWhisperSent(IChatClient target, string message);
		void OnUserJoinedChat(IChatClient joinedUser);
		void OnUserLeftChat(IChatClient leftUser, string reason, bool isNormalExit);
		void OnUserDroppedByAdmin(IChatClient droppedUser, IChatClient admin);
		void OnChannelCreated(IChatClient creator, int oldChannelNumber, string oldChannelName, int newChannelNumber, string newChannelName);
		void OnUserSwitchedChannel(IChatClient user, int oldChannelNumber, string oldChannelName, int newChannelNumber, string newChannelName);
		void OnUserDroppedFromChannel(IChatClient operatorUser, IChatClient droppedUser, int oldChannelNumber, string oldChannelName);
		void OnChannelOpChanged(IChatClient previousOp, IChatClient newOp, int channelNumber, string channelName, string channelPassword, bool previousOpLeft);
		void OnChannelPasswordChanged(IChatClient operatorUser, int channelNumber, string channelName, bool isProtected);
		void OnChannelInvite(IChatClient inviter, int channelNumber, string channelName, string channelPassword);
		void OnUserPromotedToAdmin(IChatClient promotedUser);
		void OnUserRoleChanged(IChatClient user) { }
		void OnUserRenamed(IChatClient renamedUser, string oldUsername, string newUsername);
		void OnSystemNotice(string message);
	}
}
