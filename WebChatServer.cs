using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;

namespace chat
{
	public class WebChatServer : IDisposable
	{
		private readonly Server chatServer;
		private readonly WebSettings settings;
		private readonly string serverName;
		private readonly WebTransportPortsDto transportPorts;
		private readonly string appVersion;

		private WebApplication app;
		private int running = 0;
		private int pendingConnections = 0;

		public WebChatServer(
			Server chatServer,
			WebSettings settings,
			string serverName,
			WebTransportPortsDto transportPorts)
		{
			this.chatServer = chatServer ?? throw new ArgumentNullException(nameof(chatServer));
			this.settings = settings ?? new WebSettings();
			this.serverName = string.IsNullOrWhiteSpace(serverName) ? "nccchat.local" : serverName.Trim();
			this.transportPorts = transportPorts ?? new WebTransportPortsDto();
			this.appVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.6.1";
		}

		public void Start()
		{
			if (!this.settings.IsEnabled || Interlocked.Exchange(ref running, 1) != 0)
			{
				return;
			}

			bool isDualStack = Socket.OSSupportsIPv6;
			WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
			{
				Args = Array.Empty<string>(),
				ContentRootPath = AppContext.BaseDirectory
			});

			builder.Logging.ClearProviders();
			builder.Logging.SetMinimumLevel(LogLevel.Warning);

			builder.WebHost.ConfigureKestrel(kestrel =>
			{
				kestrel.AddServerHeader = false;
				kestrel.Limits.MaxConcurrentConnections = 256;
				kestrel.Limits.MaxConcurrentUpgradedConnections = 128;
				kestrel.Limits.MaxRequestBodySize = 16 * 1024;
				kestrel.Limits.MaxRequestHeadersTotalSize = 16 * 1024;
				kestrel.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
				kestrel.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(30);

				if (isDualStack)
				{
					kestrel.ListenAnyIP(this.settings.Port);
				}
				else
				{
					kestrel.Listen(IPAddress.Any, this.settings.Port);
				}
			});

			WebApplication builtApp = builder.Build();

			if (this.settings.TrustedProxies != null && this.settings.TrustedProxies.Length > 0)
			{
				ForwardedHeadersOptions forwardedOptions = BuildForwardedHeadersOptions(this.settings.TrustedProxies);
				builtApp.UseForwardedHeaders(forwardedOptions);
			}

			if (this.settings.EnforceCanonicalHost && !string.IsNullOrEmpty(this.settings.PublicHost))
			{
				builtApp.Use(async (context, next) =>
				{
					bool isLoopbackHealthCheck =
						context.Request.Path.Equals("/healthz", StringComparison.OrdinalIgnoreCase) &&
						IsLoopbackAddress(context.Connection.RemoteIpAddress);

					if (!isLoopbackHealthCheck)
					{
						HostString reqHost = context.Request.Host;
						string normalizedHost = reqHost.HasValue ? NormalizeHostForCompare(reqHost.Host) : string.Empty;
						if (!string.Equals(normalizedHost, this.settings.PublicHost, StringComparison.OrdinalIgnoreCase))
						{
							context.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
							context.Response.ContentType = "text/plain; charset=utf-8";
							await context.Response.WriteAsync("Misdirected Request.").ConfigureAwait(false);
							return;
						}
					}

					await next().ConfigureAwait(false);
				});
			}

			// Security headers on every HTTP response
			builtApp.Use(async (context, next) =>
			{
				bool isHttps = context.Request.IsHttps;
				IHeaderDictionary headers = context.Response.Headers;
				headers["Content-Security-Policy"] = isHttps
					? "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self' wss:; frame-ancestors 'none'; base-uri 'self'; form-action 'self'"
					: "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self' ws: wss:; frame-ancestors 'none'; base-uri 'self'; form-action 'self'";
				headers["X-Content-Type-Options"] = "nosniff";
				headers["X-Frame-Options"] = "DENY";
				headers["Referrer-Policy"] = "no-referrer";
				headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
				if (isHttps && this.settings.EnableHsts)
				{
					headers["Strict-Transport-Security"] = "max-age=31536000";
				}
				await next().ConfigureAwait(false);
			});

			WebSocketOptions wsOptions = new WebSocketOptions();
			if (this.settings.PingInterval > TimeSpan.Zero)
			{
				wsOptions.KeepAliveInterval = this.settings.PingInterval;
			}
			builtApp.UseWebSockets(wsOptions);

			string webRootPath = ResolveWebRootPath();
			if (webRootPath != null)
			{
				PhysicalFileProvider fileProvider = new PhysicalFileProvider(webRootPath);
				DefaultFilesOptions defaultFilesOptions = new DefaultFilesOptions
				{
					FileProvider = fileProvider
				};
				defaultFilesOptions.DefaultFileNames.Clear();
				defaultFilesOptions.DefaultFileNames.Add("index.html");
				builtApp.UseDefaultFiles(defaultFilesOptions);

				builtApp.UseStaticFiles(new StaticFileOptions
				{
					FileProvider = fileProvider,
					OnPrepareResponse = ctx =>
					{
						string name = ctx.File.Name;
						if (name.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
						{
							ctx.Context.Response.Headers["Cache-Control"] = "no-cache";
						}
						else
						{
							ctx.Context.Response.Headers["Cache-Control"] = "public, max-age=300";
						}
					}
				});
			}
			else
			{
				Console.WriteLine("Warning: wwwroot directory not found; static web UI files will not be served.");
			}

			builtApp.MapGet("/healthz", (HttpContext ctx) =>
			{
				ctx.Response.Headers["Cache-Control"] = "no-store";
				return Results.Content("{\"status\":\"ok\"}", "application/json; charset=utf-8");
			});

			builtApp.MapGet("/api/info", (HttpContext ctx) =>
			{
				ctx.Response.Headers["Cache-Control"] = "no-store";
				int onlineUsers = WebProtocol.BuildUsersSnapshot().Count;
				int activeChannels = Server.GetActiveChannelsSnapshot().Count;
				string displayServerName =
					!string.IsNullOrEmpty(this.settings.PublicHost) &&
					string.Equals(this.serverName, IrcSettings.DefaultServerName, StringComparison.OrdinalIgnoreCase)
						? this.settings.PublicHost
						: this.serverName;

				string json = WebProtocol.Serialize(new
				{
					serverName = displayServerName,
					publicHost = this.settings.PublicHost,
					version = this.appVersion,
					onlineUsers,
					activeChannels,
					transports = this.transportPorts
				});

				return Results.Content(json, "application/json; charset=utf-8");
			});

			builtApp.Map("/ws", HandleWebSocketRequestAsync);

			this.app = builtApp;
			this.app.StartAsync().GetAwaiter().GetResult();

			string idleText = this.settings.IdleTimeout > TimeSpan.Zero
				? ((int)this.settings.IdleTimeout.TotalSeconds) + "s"
				: "disabled";
			string pingText = this.settings.PingInterval > TimeSpan.Zero
				? ((int)this.settings.PingInterval.TotalSeconds) + "s"
				: "disabled";
			string floodText = this.settings.FloodLinesPerSecond > 0
				? string.Format("{0}/s (burst {1})", this.settings.FloodLinesPerSecond, this.settings.FloodBurst)
				: "disabled";
			string endpointText = isDualStack
				? "[::]:" + this.settings.Port + " (dual-stack IPv4/IPv6)"
				: "0.0.0.0:" + this.settings.Port;
			string hostText = !string.IsNullOrEmpty(this.settings.PublicHost)
				? ", public host: " + this.settings.PublicHost + (this.settings.EnforceCanonicalHost ? " [enforced]" : string.Empty)
				: string.Empty;
			string proxyText = (this.settings.TrustedProxies != null && this.settings.TrustedProxies.Length > 0)
				? ", trusted proxies: " + string.Join(", ", this.settings.TrustedProxies)
				: string.Empty;

			Console.WriteLine("Web Chat Server started on {0} (idle timeout: {1}, keepalive: {2}, flood: {3}{4}{5}).",
				endpointText, idleText, pingText, floodText, hostText, proxyText);
		}

		public void Stop()
		{
			if (Interlocked.Exchange(ref running, 0) == 0)
			{
				return;
			}

			WebApplication activeApp = this.app;
			if (activeApp != null)
			{
				try
				{
					using CancellationTokenSource stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
					activeApp.StopAsync(stopCts.Token).GetAwaiter().GetResult();
				}
				catch
				{
				}
			}
		}

		public void Dispose()
		{
			Stop();
			WebApplication activeApp = Interlocked.Exchange(ref this.app, null);
			if (activeApp != null)
			{
				try
				{
					activeApp.DisposeAsync().AsTask().GetAwaiter().GetResult();
				}
				catch
				{
				}
			}
		}

		private async Task HandleWebSocketRequestAsync(HttpContext context)
		{
			context.Response.Headers["Cache-Control"] = "no-store";

			if (!context.WebSockets.IsWebSocketRequest)
			{
				context.Response.StatusCode = StatusCodes.Status426UpgradeRequired;
				context.Response.Headers["Upgrade"] = "websocket";
				await context.Response.WriteAsync("WebSocket upgrade required.").ConfigureAwait(false);
				return;
			}

			if (!IsOriginAllowed(context))
			{
				context.Response.StatusCode = StatusCodes.Status403Forbidden;
				await context.Response.WriteAsync("Origin not allowed.").ConfigureAwait(false);
				return;
			}

			string remoteIp = NetworkHelper.NormalizeIp(context.Connection.RemoteIpAddress);
			if (string.IsNullOrEmpty(remoteIp))
			{
				context.Response.StatusCode = StatusCodes.Status400BadRequest;
				return;
			}

			bool pendingIncremented = false;
			int pendingReleased = 0;
			void ReleasePending()
			{
				if (pendingIncremented && Interlocked.Exchange(ref pendingReleased, 1) == 0)
				{
					Interlocked.Decrement(ref pendingConnections);
				}
			}

			int currentPending = Interlocked.Increment(ref pendingConnections);
			pendingIncremented = true;
			if (currentPending > this.settings.MaxPendingConnections)
			{
				ReleasePending();
				context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
				await context.Response.WriteAsync("Too many pending connections. Please try again later.").ConfigureAwait(false);
				return;
			}

			WebSocket webSocket = null;
			try
			{
				webSocket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);

				if (!Server.TryRegisterClient(
					remoteIp,
					slotNumber => new WebClient(
						webSocket,
						this.chatServer,
						slotNumber,
						this.settings,
						remoteIp,
						ReleasePending),
					out WebClient webClient,
					out bool ipAlreadyConnected,
					out int connectedCount))
				{
					ReleasePending();
					if (ipAlreadyConnected)
					{
						await SendErrorAndCloseWebSocketAsync(
							webSocket,
							"duplicate_ip",
							"You are not allowed to connect multiple times, sorry.",
							WebCloseCodes.DuplicateIp).ConfigureAwait(false);
					}
					else
					{
						await TryCloseWebSocketAsync(webSocket, WebSocketCloseStatus.PolicyViolation, "Connection rejected").ConfigureAwait(false);
					}
					return;
				}

				Console.WriteLine("Connected clients: " + connectedCount + " (Web)");
				await webClient.RunAsync(this.app?.Lifetime.ApplicationStopping ?? CancellationToken.None).ConfigureAwait(false);
			}
			catch (ServerFullException)
			{
				ReleasePending();
				if (webSocket != null)
				{
					await SendErrorAndCloseWebSocketAsync(
						webSocket,
						"server_full",
						"Server is full. Please check back later.",
						WebCloseCodes.ServerFull).ConfigureAwait(false);
				}
			}
			catch (Exception ex) when (ex is OperationCanceledException || ex is WebSocketException || ex is ObjectDisposedException)
			{
				ReleasePending();
			}
			catch (Exception ex)
			{
				ReleasePending();
				Console.WriteLine("WebSocket session error: " + ex.Message);
			}
			finally
			{
				ReleasePending();
				try { webSocket?.Dispose(); } catch { }
			}
		}

		private bool IsOriginAllowed(HttpContext context)
		{
			string originHeader = context.Request.Headers["Origin"].ToString();
			if (string.IsNullOrWhiteSpace(originHeader))
			{
				// Allow non-browser / automated WebSocket clients that omit Origin
				return true;
			}

			if (!Uri.TryCreate(originHeader.Trim(), UriKind.Absolute, out Uri originUri))
			{
				return false;
			}

			if (!string.Equals(originUri.Scheme, "http", StringComparison.OrdinalIgnoreCase) &&
			    !string.Equals(originUri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
			{
				return false;
			}

			// Match against explicit allowlist if configured
			if (this.settings.AllowedOrigins != null && this.settings.AllowedOrigins.Length > 0)
			{
				foreach (string allowed in this.settings.AllowedOrigins)
				{
					if (string.Equals(allowed, "*", StringComparison.Ordinal))
					{
						return true;
					}

					if (Uri.TryCreate(allowed, UriKind.Absolute, out Uri allowedUri))
					{
						if (string.Equals(originUri.Scheme, allowedUri.Scheme, StringComparison.OrdinalIgnoreCase) &&
						    string.Equals(originUri.Host, allowedUri.Host, StringComparison.OrdinalIgnoreCase) &&
						    originUri.Port == allowedUri.Port)
						{
							return true;
						}
					}
					else if (string.Equals(originUri.Host, allowed, StringComparison.OrdinalIgnoreCase) &&
					         (!context.Request.IsHttps || string.Equals(originUri.Scheme, "https", StringComparison.OrdinalIgnoreCase)))
					{
						return true;
					}
				}
			}

			// Default same-origin check against HTTP Host header (preventing http:// -> wss:// downgrade)
			if (context.Request.IsHttps &&
			    !string.Equals(originUri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
			{
				return false;
			}

			HostString requestHost = context.Request.Host;
			if (!requestHost.HasValue)
			{
				return false;
			}

			string normalizedOriginHost = NormalizeHostForCompare(originUri.Host);
			string normalizedRequestHost = NormalizeHostForCompare(requestHost.Host);
			if (!string.Equals(normalizedOriginHost, normalizedRequestHost, StringComparison.OrdinalIgnoreCase))
			{
				return false;
			}

			if (requestHost.Port.HasValue)
			{
				return originUri.Port == requestHost.Port.Value;
			}

			return originUri.IsDefaultPort;
		}

		private static bool IsLoopbackAddress(IPAddress address)
		{
			if (address == null)
			{
				return false;
			}

			if (address.IsIPv4MappedToIPv6)
			{
				address = address.MapToIPv4();
			}

			return IPAddress.IsLoopback(address);
		}

		private static string NormalizeHostForCompare(string host)
		{
			if (string.IsNullOrEmpty(host))
			{
				return string.Empty;
			}

			string trimmed = host.Trim();
			if (trimmed.StartsWith("[", StringComparison.Ordinal) && trimmed.EndsWith("]", StringComparison.Ordinal))
			{
				trimmed = trimmed.Substring(1, trimmed.Length - 2);
			}

			if (IPAddress.TryParse(trimmed, out IPAddress addr))
			{
				return NetworkHelper.NormalizeIp(addr);
			}

			return trimmed;
		}

		private static ForwardedHeadersOptions BuildForwardedHeadersOptions(string[] entries)
		{
			ForwardedHeadersOptions options = new ForwardedHeadersOptions
			{
				ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
				ForwardLimit = 1
			};

			options.KnownProxies.Clear();
			options.KnownIPNetworks.Clear();

			foreach (string rawEntry in entries)
			{
				if (string.IsNullOrWhiteSpace(rawEntry))
				{
					continue;
				}

				string entry = rawEntry.Trim();
				if (entry.Contains('/'))
				{
					if (System.Net.IPNetwork.TryParse(entry, out System.Net.IPNetwork network))
					{
						options.KnownIPNetworks.Add(network);
						if (network.BaseAddress.AddressFamily == AddressFamily.InterNetwork)
						{
							// Also add IPv4-mapped IPv6 CIDR for dual-stack Kestrel sockets
							options.KnownIPNetworks.Add(new System.Net.IPNetwork(network.BaseAddress.MapToIPv6(), 96 + network.PrefixLength));
						}
					}
					else
					{
						Console.WriteLine("Warning: invalid CIDR in TrustedProxies '{0}'; ignoring.", entry);
					}
				}
				else if (IPAddress.TryParse(entry, out IPAddress ip))
				{
					options.KnownProxies.Add(ip);
					if (ip.AddressFamily == AddressFamily.InterNetwork)
					{
						// Also add IPv4-mapped IPv6 form for dual-stack Kestrel sockets
						options.KnownProxies.Add(ip.MapToIPv6());
					}
				}
				else
				{
					Console.WriteLine("Warning: invalid IP in TrustedProxies '{0}'; ignoring.", entry);
				}
			}

			return options;
		}

		private static string ResolveWebRootPath()
		{
			string baseWwwroot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
			if (Directory.Exists(baseWwwroot))
			{
				return baseWwwroot;
			}

			string cwdWwwroot = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot");
			if (Directory.Exists(cwdWwwroot))
			{
				return cwdWwwroot;
			}

			return null;
		}

		private static async Task SendErrorAndCloseWebSocketAsync(
			WebSocket webSocket,
			string code,
			string message,
			WebSocketCloseStatus closeStatus)
		{
			try
			{
				if (webSocket.State == WebSocketState.Open)
				{
					string json = WebProtocol.Serialize(new
					{
						type = "error",
						code,
						message,
						ts = WebProtocol.UtcNowIso()
					});
					byte[] payload = Encoding.UTF8.GetBytes(json);
					using CancellationTokenSource cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
					await webSocket.SendAsync(
						new ArraySegment<byte>(payload),
						WebSocketMessageType.Text,
						endOfMessage: true,
						cancellationToken: cts.Token).ConfigureAwait(false);
				}
			}
			catch
			{
			}

			await TryCloseWebSocketAsync(webSocket, closeStatus, message).ConfigureAwait(false);
		}

		private static async Task TryCloseWebSocketAsync(
			WebSocket webSocket,
			WebSocketCloseStatus status,
			string description)
		{
			try
			{
				if (webSocket.State == WebSocketState.Open || webSocket.State == WebSocketState.CloseReceived)
				{
					using CancellationTokenSource cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
					await webSocket.CloseOutputAsync(status, description ?? "Disconnected", cts.Token).ConfigureAwait(false);
				}
			}
			catch
			{
			}
		}
	}
}
