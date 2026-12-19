using System;
using System.IO;
using System.Text;
using UnityEngine;

namespace Nox.Control.Runtime.Server {
	/// <summary>
	/// Answers of the MCP requests that carry an idempotency key, kept on disk so a request can be
	/// replayed after a domain reload without running twice. A claim file guards an execution in
	/// progress; it is owned by the domain that wrote it, so a claim left by a previous domain is
	/// replaced instead of blocking the retry.
	/// </summary>
	internal static class RequestJournal {
		private const double RESPONSE_TTL_SECONDS = 600.0;
		private const int    MAX_KEY_LENGTH      = 96;
		private const long   MAX_RESPONSE_BYTES  = 8L * 1024 * 1024;

		private static readonly string Owner = Guid.NewGuid().ToString("N");
		private static string _directory;

		internal static void Configure(string temporaryCachePath) {
			var root = string.IsNullOrEmpty(temporaryCachePath)
				? Path.GetTempPath()
				: temporaryCachePath;

			_directory = Path.Combine(root, "nox-control", "requests");
			try {
				Directory.CreateDirectory(_directory);
			} catch {
				// The journal is an optimisation: a read-only temp folder only disables replays.
			}
		}

		private static string Folder {
			get {
				if (_directory == null)
					Configure(null);
				return _directory;
			}
		}

		internal static bool TryNormalizeKey(string value, out string key) {
			key = null;
			if (string.IsNullOrEmpty(value) || value.Length > MAX_KEY_LENGTH)
				return false;

			for (var i = 0; i < value.Length; i++) {
				var c = value[i];
				if (c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9' || c == '-' || c == '_')
					continue;

				return false;
			}

			key = value;
			return true;
		}

		internal static bool TryGetResponse(string key, out string response) {
			response = null;
			try {
				var path = ResponsePath(key);
				if (!File.Exists(path))
					return false;

				if (IsOlderThan(path, RESPONSE_TTL_SECONDS)) {
					File.Delete(path);
					return false;
				}

				response = File.ReadAllText(path, Encoding.UTF8);
				return response.Length > 0;
			} catch {
				return false;
			}
		}

		internal static bool TryClaim(string key) {
			var path = ClaimPath(key);
			try {
				if (File.Exists(path)) {
					if (IsOlderThan(path, RESPONSE_TTL_SECONDS))
						File.Delete(path);
					else if (File.ReadAllText(path, Encoding.UTF8) == Owner)
						return false;
					else
						File.Delete(path);
				}

				File.WriteAllText(path, Owner, Encoding.UTF8);
				Prune();
				return true;
			} catch {
				return false;
			}
		}

		internal static void Complete(string key, string response) {
			try {
				var path = ResponsePath(key);
				var temp = path + ".tmp";
				if (response != null && Encoding.UTF8.GetByteCount(response) <= MAX_RESPONSE_BYTES) {
					File.WriteAllText(temp, response, Encoding.UTF8);
					if (File.Exists(path))
						File.Delete(path);
					File.Move(temp, path);
				}
			} catch {
				// The response still goes out; only a later replay would re-run the request.
			}

			Release(key);
		}

		internal static void Release(string key) {
			try {
				var path = ClaimPath(key);
				if (File.Exists(path) && File.ReadAllText(path, Encoding.UTF8) == Owner)
					File.Delete(path);
			} catch {
				// Nothing to release.
			}
		}

		private static void Prune() {
			try {
				var files = Directory.GetFiles(Folder);
				for (var i = 0; i < files.Length; i++)
					if (IsOlderThan(files[i], RESPONSE_TTL_SECONDS))
						File.Delete(files[i]);
			} catch {
				// Best effort.
			}
		}

		private static bool IsOlderThan(string path, double seconds)
			=> (DateTime.UtcNow - File.GetLastWriteTimeUtc(path)).TotalSeconds > seconds;

		private static string ResponsePath(string key)
			=> Path.Combine(Folder, key + ".json");

		private static string ClaimPath(string key)
			=> Path.Combine(Folder, key + ".claim");
	}
}
