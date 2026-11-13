using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using Cysharp.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Nox.CCK.Control;
using Nox.CCK.Mods.Cores;
using Nox.CCK.Mods.Events;
using Nox.CCK.Mods.Initializers;
using Nox.CCK.Utils;
using Nox.Control.Runtime.Handlers;
using Nox.Control.Runtime.Permissions;
using Nox.Control.Runtime.Server;
using Nox.Control.Server;
using EventHandler = Nox.Control.Runtime.Handlers.EventHandler;
using Nox.CCK.Language;

namespace Nox.Control.Runtime {
	public class Main : IMainModInitializer, IControlAPI {
		internal static ControlServer    Server;
		internal static IMainModCoreAPI  CoreAPI;
		internal static Main             Instance;

		private OperationManager _manager;
		private EventSubscription[] _events = Array.Empty<EventSubscription>();

		private LoggerHandler _logger;
		private LanguagePack _pack;

		private (uint, IOperator)[] _operators = Array.Empty<(uint, IOperator)>();

		public void OnInitializeMain(IMainModCoreAPI api) {
			CoreAPI  = api;
			Instance = this;
			_manager = new OperationManager();

			_logger = new LoggerHandler();

			// Register all operators (like terminal's _defaultCommands)
			_operators = new (uint, IOperator)[] {
				(0u, new ConfigGet()),
				(0u, new ConfigSet()),
				(0u, new ConfigReload()),
				(0u, new HierarchyScenesList()),
				(0u, new HierarchyScenesGet()),
				(0u, new HierarchySearch()),
				(0u, new ModList()),
				(0u, new ModGet()),
				(0u, _logger),
				(0u, new PermissionList()),
				(0u, new PermissionGrant()),
				(0u, new PermissionDeny()),
				(0u, new PermissionRevoke()),
				(0u, new PermissionGet()),
				(0u, new Screenshot()),
				#if UNITY_EDITOR
				(0u, new EditorGetPlayState()),
				(0u, new EditorPlay()),
				(0u, new EditorStop()),
				(0u, new MenuSearch()),
				(0u, new MenuTrigger()),
				#endif
			};

			for (var i = 0; i < _operators.Length; i++)
				_operators[i].Item1 = _manager.Register(_operators[i].Item2);

			ReloadAsync().Forget();
			_logger.Listen();

			// Register the permission localization pack
			_pack = api.AssetAPI.GetAsset<LanguagePack>("lang.asset");
			LanguageManager.AddPack(_pack);

			// Subscribe to permission updates to refresh settings
			PermissionEvents.OnPermissionRequest.AddListener(_ => PermissionSettingsManager.Refresh());
			PermissionEvents.OnPermissionDecision.AddListener(_ => PermissionSettingsManager.Refresh());

			PermissionSettingsManager.Refresh();

			_events = new[] {
				api.EventAPI.Subscribe(null, EventHandler.OnEvent)
			};
		}

		private static async UniTaskVoid ReloadAsync() {
			if (Server != null) {
				Shutdown("reload");

				// Wait a moment to make sure every asynchronous task has finished
				await UniTask.Delay(100);
			}

			// Whole start-up is guarded: a bad value in the config (or a port taken between the
			// check and the bind) must not escape as an unobserved task exception — the panel
			// reports the server as stopped instead, and the user can fix the config.
			try {
				var address       = ControlConfigs.BindAddress;
				var listenHost    = ControlConfigs.ListenHost;
				var preferredPort = ControlConfigs.Port;
				var mcpEnabled    = ControlConfigs.McpEnabled;
				var port          = ResolvePort(preferredPort);

				// Ensure the API token is generated at startup (persisted in config)
				McpDispatcher.GetOrCreateToken();

				Server = new ControlServer(
					address,
					port,
					listenHost: listenHost,
					enableMcp: mcpEnabled
				);

				Server.OnClientConnected.AddListener(OnClientConnected);
				Server.OnClientDisconnected.AddListener(OnClientDisconnected);
				Server.OnEventReceived.AddListener(OnDataReceived);

				try {
					Server.Listen();
					LogSafely(LogType.Log, $"Control Server started on port {Server.GetPort()}");
				} catch (SocketException ex) {
					LogSafely(LogType.Error, $"Failed to start Control Server on port {port}: {ex.Message}");

					// Try to get a different free port and retry
					var freePort = GetFreePort();
					if (freePort == port) {
						Server = null;
						return;
					}

					LogSafely(LogType.Log, $"Retrying with alternative port {freePort}...");
					Server = new ControlServer(
						address,
						freePort,
						listenHost: listenHost,
						enableMcp: mcpEnabled
					);
					Server.OnClientConnected.AddListener(OnClientConnected);
					Server.OnClientDisconnected.AddListener(OnClientDisconnected);
					Server.OnEventReceived.AddListener(OnDataReceived);

					try {
						Server.Listen();
						LogSafely(LogType.Log, $"Control Server started on alternative port {Server.GetPort()}");
					} catch (SocketException retryEx) {
						LogSafely(LogType.Error, $"Failed to start Control Server on alternative port {freePort}: {retryEx.Message}");
						Server = null;
					}
				}
			} catch (Exception ex) {
				LogSafely(LogType.Error, $"Control Server could not be started: {ex.Message}");
				Server = null;
			}
		}

		private static void OnDataReceived(IClient arg0, string arg1, params object[] arg2) {
			if (CoreAPI == null) return;
			List<object> data = new() { arg0, arg1 };
			data.AddRange(arg2);
			CoreAPI.EventAPI.Emit("control:data", data.ToArray());

			// Route to the matching operator via ExecuteAsync (same path as MCP)
			var jArgs = arg2.Length > 0
				? JToken.FromObject(arg2.Length == 1 ? arg2[0] : arg2)
				: JObject.Parse("{}");
			Instance.ExecuteAsync(arg1, jArgs)
				.ContinueWith(result => arg0.Send(arg1, result.ToToken()).Forget())
				.Forget();
		}

		private static void OnClientDisconnected(IClient arg0) {
			if (CoreAPI == null) return;
			CoreAPI.LoggerAPI.Log($"Client disconnected: {arg0.GetEndPoint()}");
			CoreAPI.EventAPI.Emit("control:disconnected", arg0);
		}

		private static void OnClientConnected(IClient arg0) {
			if (CoreAPI == null) return;
			CoreAPI.LoggerAPI.Log($"Client connected: {arg0.GetEndPoint()}");
			CoreAPI.EventAPI.Emit("control:connected", arg0);
		}

		public void OnDisposeMain() {
			try {
				foreach (var sub in _events)
					CoreAPI.EventAPI.Unsubscribe(sub);
				_logger?.Dispose();

				// Remove permission settings
				PermissionSettingsManager.Remove();

				// Remove language pack
				LanguageManager.RemovePack(_pack);

				// Unregister all operators
				for (var i = 0; i < _operators.Length; i++)
					_manager.Unregister(_operators[i].Item1);
				_operators = Array.Empty<(uint, IOperator)>();

			} catch (Exception ex) {
				CoreAPI?.LoggerAPI.LogError($"Error disposing Control Server: {ex.Message}");
			} finally {
				// In the finally block: even if the teardown above threw, the socket must be released.
				Shutdown("dispose");

				CoreAPI  = null;
				Instance = null;
				_manager = null;
			}
		}

		#region Shutdown

		/// <summary>
		/// Restarts the control server so it picks up the current configuration (port, listen host,
		/// MCP transport). Returns <c>false</c> — without touching anything — when no server is
		/// running, which is the case in the editor outside play mode: the values are then applied
		/// at the next start.
		/// </summary>
		public static bool RestartIfRunning() {
			if (Server == null || !Server.IsRunning())
				return false;

			ReloadAsync().Forget();
			return true;
		}

		/// <summary>
		/// Stops and immediately releases the server (HTTP + WebSocket), and forgets the instance.
		/// Idempotent: with no active server, does nothing.
		/// <para>
		/// Called on configuration reload and on mod teardown. That teardown is what
		/// releases the port: the loader guarantees it runs before a domain reload
		/// (<c>LoaderManager.DisposeSync</c>, hooked to
		/// <c>AssemblyReloadEvents.beforeAssemblyReload</c> et <c>Application.quitting</c>).
		/// </para>
		/// </summary>
		/// <param name="reason">Origin of the call, for logging.</param>
		internal static void Shutdown(string reason) {
			var server = Server;
			Server = null;

			if (server == null)
				return;

			try {
				var port = server.GetPort();

				// Remove all listeners before disposing to avoid calls during dispose
				server.OnClientConnected.RemoveAllListeners();
				server.OnClientDisconnected.RemoveAllListeners();
				server.OnEventReceived.RemoveAllListeners();

				server.Dispose();
				LogSafely(LogType.Log, $"Control Server stopped on port {port} ({reason})");
			} catch (Exception ex) {
				LogSafely(LogType.Error, $"Failed to stop Control Server ({reason}): {ex.Message}");
			}
		}

		/// <summary>
		/// Logs through the mod API without ever letting the logging itself throw.
		/// <para>
		/// The logger raises an event that other mods (and <c>LoggerHandler</c>) subscribe to: with
		/// the server already gone, one of those callbacks used to fail and the exception escaped
		/// the <c>catch</c> above, aborting <c>ReloadAsync</c> before it could rebind the server.
		/// </para>
		/// </summary>
		private static void LogSafely(LogType type, string message) {
			try {
				if (type == LogType.Error)
					CoreAPI?.LoggerAPI.LogError(message);
				else CoreAPI?.LoggerAPI.Log(message);
			} catch (Exception e) {
				// Last resort: the Unity console, which cannot re-enter the mod logger.
				UnityEngine.Debug.Log($"[nox.control] {message} (logging failed: {e.Message})");
			}
		}

		#endregion

		#region IControlAPI

		public IOperator[] GetRegistered()
			=> _manager == null
				? Array.Empty<IOperator>()
				: _manager.Operators
					.ConvertAll(o => o.Item2)
					.ToArray();

		public uint Register(IOperator op)
			=> _manager?.Register(op) ?? 0u;

		public void Unregister(uint id)
			=> _manager?.Unregister(id);

		#endregion

		public async UniTask<OperatorOutput> ExecuteAsync(string name, JToken args) {
			if (_manager == null)
				return OperatorOutput.Error("Control is not running");

			var op = _manager.Operators
				.Select(o => o.Item2)
				.FirstOrDefault(o => o.Name == name);

			if (op == null)
				return OperatorOutput.Error($"Operator '{name}' not found");

            try {
				var input  = new OperatorInput(args);
				var output = await op.Execute(input);

				// OperatorOutput is the reference implementation; a mod may only implement
				// IOutput, in which case we fall back to a serialized value as-is.
				return output as OperatorOutput ?? OperatorOutput.Ok(output);
			} catch (Exception ex) {
				Logger.LogError($"Operator '{name}' failed: {ex.Message}", tag: nameof(OperationManager));
				return OperatorOutput.Error(ex.Message);
			}
		}

		/// <summary>
		/// Returns the configured port if it is free, otherwise a random free port.
		/// </summary>
		/// <param name="preferredPort">Port requested by the configuration.</param>
		private static int ResolvePort(int preferredPort) {
			if (IsUsablePort(preferredPort))
				return preferredPort;

			var freePort = GetFreePort();
			Logger.LogWarning(
				$"Configured port {preferredPort} is busy, using free port {freePort} instead. "
				+ $"Set \"{ControlConfigs.PORT_KEY}\" to pin the endpoint."
			);
			return freePort;
		}

		/// <summary>
		/// Tests whether a port can be bound, with the same options as the websocket server
		/// (see <see cref="Server.ControlServer"/>): without <c>ReuseAddress</c> the probe would fail
		/// for a port whose previous run still has a connection in TIME_WAIT, while the actual
		/// bind would succeed.
		/// </summary>
		private static bool IsUsablePort(int port) {
			try {
				var listener = new TcpListener(IPAddress.Any, port);
				listener.Server.SetSocketOption(
					SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true
				);

				listener.Start();
				listener.Stop();
				return true;
			} catch (Exception ex) {
				Logger.Log($"Port {port} is not available ({ex.Message}).");
				return false;
			}
		}

		private static int GetFreePort() {
			try {
				var listener = new TcpListener(IPAddress.Any, 0);
				listener.Start();
				var port = ((IPEndPoint)listener.LocalEndpoint).Port;
				listener.Stop();
				return port;
			} catch (Exception ex) {
				Logger.LogError($"Failed to get free port: {ex.Message}");
				// Return a high port number as last resort
				return 8000 + new Random().Next(1000, 9999);
			}
		}

	}
}
