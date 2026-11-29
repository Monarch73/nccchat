using System;

namespace chat
{
	public interface IClientTransport
	{
		string RemoteIp { get; }
		bool RequiresTelnetNegotiation { get; }
		void Start(Action<byte[], int> onDataReceived, Action onClosed);
		bool TryWrite(byte[] data, int offset, int count);
		bool TryWriteByte(byte value);
		void Close();
	}
}
