using System;
using System.Net;
using System.Net.Sockets;

namespace chat
{
	public static class NetworkHelper
	{
		public static TcpListener CreateAndStartListener(int port, out bool isDualStack)
		{
			if (Socket.OSSupportsIPv6)
			{
				TcpListener dualStackListener = null;
				try
				{
					dualStackListener = TcpListener.Create(port);
					dualStackListener.Start();
					isDualStack = true;
					return dualStackListener;
				}
				catch (SocketException ex) when (IsIPv6UnsupportedError(ex))
				{
					try { dualStackListener?.Stop(); } catch { }
				}
			}

			TcpListener ipv4Listener = new TcpListener(IPAddress.Any, port);
			ipv4Listener.Start();
			isDualStack = false;
			return ipv4Listener;
		}

		public static bool IsIPv6UnsupportedError(SocketException ex)
		{
			if (ex == null)
			{
				return false;
			}

			return ex.SocketErrorCode == SocketError.AddressFamilyNotSupported ||
			       ex.SocketErrorCode == SocketError.ProtocolNotSupported ||
			       ex.SocketErrorCode == SocketError.ProtocolOption;
		}

		public static string NormalizeIp(IPAddress address)
		{
			if (address == null)
			{
				return null;
			}

			if (address.IsIPv4MappedToIPv6)
			{
				return address.MapToIPv4().ToString();
			}

			return address.ToString();
		}

		public static string FormatListenEndpoint(EndPoint endPoint, bool isDualStack)
		{
			if (endPoint == null)
			{
				return "unknown";
			}

			return isDualStack
				? endPoint + " (dual-stack IPv4/IPv6)"
				: endPoint.ToString();
		}
	}
}
