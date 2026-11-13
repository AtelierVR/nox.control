using System.Threading.Tasks;
using EmbedIO;
using Nox.CCK.Utils;

namespace Nox.Control.Runtime.Server.Modules {
	/// <summary>
	/// Logs every request reaching the server, before the module that handles it
	/// (<see cref="ApiModule"/>, <see cref="McpModule"/>, <see cref="EventModule"/>).
	/// </summary>
	internal sealed class PassThroughModule  : WebModuleBase {
		public PassThroughModule() : base("/") { }

		/// <inheritdoc />
		public override bool IsFinalHandler => false;

		/// <inheritdoc />
		protected override Task OnRequestAsync(IHttpContext context) {
			var request = context.Request;

			var method = request.HttpMethod?.ToUpperInvariant();
			var path   = ControlServer.RelativePath(context, BaseRoute);
			var query  = request.Url?.Query;
			var ip     = request.RemoteEndPoint?.Address?.ToString() ?? "unknown";

			var line = $"[{ip}] {method} /{path}{query}";

			// A WebSocket lives as long as its connection: log it right away.
			if (request.IsWebSocketRequest) {
				Logger.Log(line, tag: nameof(ControlServer));
				return Task.CompletedTask;
			}

			// Plain HTTP request: keep the entry for the handling module, which can add details
			// (tool called, operator name, error, ...), and write it once the context closes.
			// The request is also counted as in flight until then, so the editor can defer a domain
			// reload that would drop the response (see ControlServer.InFlightRequests).
			var requestLog = new RequestLog(line);
			context.Items[ControlServer.RequestLogKey] = requestLog;

			ControlServer.EnterRequest();
			context.OnClose(_ => {
				ControlServer.ExitRequest();
				Logger.Log(requestLog, tag: nameof(ControlServer));
			});

			return Task.CompletedTask;
		}
	}
}
