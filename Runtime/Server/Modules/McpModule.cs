using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Cysharp.Threading.Tasks;
using EmbedIO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Nox.Control.Server;
using Logger = Nox.CCK.Utils.Logger;

namespace Nox.Control.Runtime.Server.Modules {
	/// <summary>
	/// HTTP module of the MCP entry point (JSON-RPC 2.0), mounted on <c>/mcp</c>.
	/// <para>
	/// This is the transport used by MCP clients (VS Code, etc.): a single port for
	/// the events WebSocket, the REST API and MCP.
	/// </para>
	/// </summary>
	internal sealed class McpModule : WebModuleBase {
		public McpModule(string baseRoute) : base(baseRoute) { }

		/// <inheritdoc />
		public override bool IsFinalHandler => true;

		protected override async Task OnRequestAsync(IHttpContext context) {
			var method = context.Request.HttpMethod?.ToUpperInvariant();

			if (method == "OPTIONS") {
				context.Response.SetEmptyResponse(204);
				return;
			}

			if (method != "POST") {
				await SendJsonAsync(context, 405, JObject.FromObject(new { error = "Method not allowed" }));
				return;
			}

			if (!ControlServer.IsAuthorized(context)) {
				await SendJsonAsync(context, 401, JObject.FromObject(new {
					jsonrpc = "2.0",
					error   = new { code = -32001, message = "Unauthorized: invalid or missing token." }
				}));
				return;
			}

			var body = await context.GetRequestBodyAsStringAsync();
			if (string.IsNullOrEmpty(body)) {
				await SendJsonAsync(context, 400, JObject.FromObject(new {
					jsonrpc = "2.0",
					error   = new { code = -32600, message = "Invalid Request" }
				}));
				return;
			}

			JsonRpcRequest request;
			try {
				request = JsonConvert.DeserializeObject<JsonRpcRequest>(body);
				if (request == null || request.JsonRpc != "2.0") {
					await SendJsonAsync(context, 400, JObject.FromObject(new {
						jsonrpc = "2.0",
						error   = new { code = -32600, message = "Invalid Request" }
					}));
					return;
				}
			} catch {
				await SendJsonAsync(context, 400, JObject.FromObject(new {
					jsonrpc = "2.0",
					error   = new { code = -32700, message = "Parse error" }
				}));
				return;
			}

			// Inject the token (validated above) into the params for the dispatcher
			if (request.Params is JObject p)
				p["token"] = McpDispatcher.GetOrCreateToken();

			// Details on the request log line (written by PassThroughModule): the JSON-RPC method,
			// plus the tool name when the client calls one.
			ControlServer.AddRequestDetail(context, Describe(request));

			// Notification: no response body (JSON-RPC spec)
			if (request.Id == null) {
				context.Response.SetEmptyResponse(202);
				return;
			}

			try {
				// Requests coming through EmbedIO run on a thread-pool thread: operators
				// and McpDispatcher touch Unity APIs (e.g. Application.productName inside
				// `initialize`), which require the main thread.
				// This is what the previous WebSocket MCP transport did.
				await UniTask.SwitchToMainThread();

				var result = await McpDispatcher.DispatchAsync(request.Method, request.Params);
				await SendJsonAsync(context, 200, JObject.FromObject(new {
					jsonrpc = "2.0",
					id      = request.Id,
					result
				}));
			} catch (UnauthorizedAccessException ex) {
				await SendJsonAsync(context, 200, JObject.FromObject(new {
					jsonrpc = "2.0",
					id      = request.Id,
					error   = new { code = -32001, message = $"Unauthorized: {ex.Message}" }
				}));
			} catch (ArgumentException ex) {
				await SendJsonAsync(context, 200, JObject.FromObject(new {
					jsonrpc = "2.0",
					id      = request.Id,
					error   = new { code = -32602, message = $"Invalid params: {ex.Message}" }
				}));
			} catch (KeyNotFoundException) {
				await SendJsonAsync(context, 200, JObject.FromObject(new {
					jsonrpc = "2.0",
					id      = request.Id,
					error   = new { code = -32601, message = $"Method not found: {request.Method}" }
				}));
			} catch (OperationCanceledException) {
				// The client aborted the request (or the editor is reloading): nothing can be delivered.
			} catch (Exception ex) {
				Logger.LogWarning($"MCP error: {ex.Message}", tag: nameof(McpModule));
				ControlServer.AddRequestDetail(context, $"error: {ex.Message}");
				await SendJsonAsync(context, 200, JObject.FromObject(new {
					jsonrpc = "2.0",
					id      = request.Id,
					error   = new { code = -32603, message = $"Internal error: {ex.Message}" }
				}));
			}
		}

		/// <summary>
		/// Writes a JSON-RPC response, ignoring failures caused by a client that already went away.
		/// <para>
		/// A domain reload (entering play mode, script recompile) tears the HTTP server down and with it
		/// the socket of any request still pending: writing the response then throws, and the exception
		/// would replace the real result with a second failure. The client is gone either way, so the
		/// write is best effort.
		/// </para>
		/// </summary>
		private static async Task SendJsonAsync(IHttpContext context, int status, JObject payload) {
			try {
				await ControlServer.SendJsonAsync(context, status, payload);
			} catch (Exception) {
				// Socket closed by the client or by a server restart: nothing left to deliver.
			}
		}

		/// <summary>Short description of the request, used as a detail on the request log line.</summary>
		private static string Describe(JsonRpcRequest request) {
			if (request.Params is JObject parameters) {
				var name = parameters["name"]?.ToString();
				if (!string.IsNullOrEmpty(name))
					return $"{request.Method} {name}";
			}

			return request.Method;
		}

		/// <summary>JSON-RPC 2.0 request as sent by an MCP client.</summary>
		private class JsonRpcRequest {
			[JsonProperty("jsonrpc")] public string JsonRpc { get; set; }
			[JsonProperty("id")]      public object Id      { get; set; }
			[JsonProperty("method")]  public string Method  { get; set; }
			[JsonProperty("params")]  public JToken Params  { get; set; }
		}
	}
}
