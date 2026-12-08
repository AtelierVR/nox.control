using System;
using System.IO;

namespace Nox.Control.Runtime.Mcp {
	/// <summary>
	/// The command line client shipped with this package (<c>Tools~/mcp.js</c>): it talks the same MCP endpoint
	/// as an editor integration but waits through a domain reload instead of failing, so a call can be issued
	/// from a terminal at any moment.
	/// <para>
	/// The clients get the path of the script of the package itself, resolved from the folder the loader gave this
	/// mod: there is one copy of the tool, the one versioned here, and a missing one is an error rather than a
	/// silently different path.
	/// </para>
	/// </summary>
	public static class McpTools {
		/// <summary>Entry point of the tool.</summary>
		public const string ENTRY = "mcp.js";

		/// <summary>Key of the module data holding the folder the mod was loaded from.</summary>
		private const string FOLDER = "folder";

		private static string _folder;
		private static bool _resolved;

		/// <summary>Folder of the script.</summary>
		/// <exception cref="InvalidOperationException">The module has no folder, so the package cannot be located.</exception>
		/// <exception cref="FileNotFoundException">The script is not in that folder.</exception>
		public static string Folder {
			get {
				if (!_resolved) {
					_folder = Resolve();
					_resolved = true;
				}

				return _folder;
			}
		}

		/// <summary>Path a client runs.</summary>
		public static string Executable
			=> Path.Combine(Folder, ENTRY);

		private static string Resolve() {
			var module = Main.CoreAPI?.ModAPI
				?.GetSelf()
				?.GetData<string>(FOLDER);

			if (string.IsNullOrEmpty(module))
				throw new InvalidOperationException(
					"The module of nox.control has no folder: the command line client cannot be located."
				);

			var folder = Path.Combine(module, "Tools~");

			if (!File.Exists(Path.Combine(folder, ENTRY)))
				throw new FileNotFoundException(
					$"The command line client '{ENTRY}' is missing from {folder}.",
					Path.Combine(folder, ENTRY)
				);

			return Path.GetFullPath(folder);
		}
	}
}
