using System.Collections.Generic;

namespace Nox.Control.Runtime.Server {
	/// <summary>
	/// Log line of a single HTTP request.
	/// <para>
	/// <see cref="Modules.PassThroughModule"/> creates it for every plain HTTP request and writes
	/// it when the context closes; the module that actually handles the request can attach details
	/// in the meantime (MCP method and tool called, operator name, error, ...) through
	/// <see cref="ControlServer.AddRequestDetail"/>.
	/// </para>
	/// <para>
	/// Details may come from a thread-pool thread while the entry is written from another one,
	/// hence the lock on the list.
	/// </para>
	/// </summary>
	internal sealed class RequestLog {
		private readonly string       _line;
		private readonly List<string> _details = new();

		public RequestLog(string line)
			=> _line = line;

		/// <summary>Appends a detail to the entry (no-op when it is null or empty).</summary>
		public void Add(string detail) {
			if (string.IsNullOrEmpty(detail)) return;

			lock (_details)
				_details.Add(detail);
		}

		/// <summary>Request line, followed by the details when there are some.</summary>
		public override string ToString() {
			lock (_details)
				return _details.Count == 0
					? _line
					: $"{_line} ({string.Join(", ", _details)})";
		}
	}
}
