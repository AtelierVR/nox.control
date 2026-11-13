using System;
using System.Collections.Generic;
using System.Diagnostics;
using Cysharp.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Nox.CCK.Control;
using Nox.Control.Editor.Scripting;
using Nox.Control.Runtime.Server;
using UnityEditor;
using Logger = Nox.CCK.Utils.Logger;

namespace Nox.Control.Editor.Reload {
	/// <summary>
	/// Editor-only operator that makes Unity re-import the assets, recompile the <c>.cs</c> files that
	/// were added or updated, and/or reload the scripting domain â€” while keeping the answer.
	///
	/// <para>
	/// <b>How the answer survives the reload:</b> the whole operation ends with a domain reload, which
	/// tears the server down and destroys the socket of the pending request â€” the client (VS Code
	/// Copilot Chat among others) then reports the call as cancelled and its result is lost. The guard
	/// (<see cref="ReloadGuard.HoldNow"/> at the start of the call) takes
	/// <see cref="EditorApplication.LockReloadAssemblies"/> so that reload waits for the response, while
	/// the compilation itself still runs and can be awaited here (measured: with the hold taken,
	/// <c>isCompiling</c> does become true after an import).
	/// </para>
	///
	/// <para>
	/// <c>mode=status</c> reports what ran last â€” from <see cref="SessionState"/>, so the answer survives
	/// the domain reload â€” for the client that asks again once the editor is back.
	/// </para>
	/// </summary>
	public sealed class EditorReloadOperator : CodeOperatorBase {
		public override string Name => "editor_reload";

		public override string Description
			=> "Editor-only. Re-imports the assets (waiting for the import), waits for the compilation of the .cs files that were added, updated or re-imported, and lets the domain reload that follows happen right after this answer is sent â€” so the call is never cancelled by it. "
			 + "mode: 'assets' (import only), 'scripts' (wait for the compilation), 'domain' (reload the domain once this answer is out), 'all' (import + compilation, default), 'status' (what ran last + current state). "
			 + "Use status after the editor is back to read the previous operation (it survives the reload). "
			 + "In Play mode Unity postpones script compilation: the call answers at once without compiling unless stop_play (leave Play) or allow_recompile_in_play (compile now, the game session restarts) is set. "
			 + "Works with the editor unfocused: the import is synchronous, the wait is bounded (the answer then says pending) instead of waiting for the window to be clicked.";

		public override ISchema Schema => new InputSchema()
			.Property<string>("mode", "assets | scripts | domain | all | status (default: all).")
			.Property<bool>("force", "Re-import everything (AssetDatabase.ForceUpdate) instead of only what changed; slow on a big project (default false).")
			.Property<bool>("stop_play", "In Play mode: leave Play mode so the pending scripts compile (the MCP server is unavailable during that transition).")
			.Property<bool>("allow_recompile_in_play", "In Play mode: switch Unity to 'Recompile And Continue Playing' so the scripts compile now — the domain reloads and the game session restarts (the MCP server is unavailable during the reload). The preference is restored afterwards.")
			.Property<double>("timeout", "Longest wait, in seconds, for the asset import and the compilation (default 300).");

		/// <summary>How long to wait for the compilation requested by the import to start.</summary>
		private const double COMPILE_START_GRACE_SECONDS = 3.0;

		/// <summary>
		/// Upper bound of a wait while the editor is not focused: Unity throttles its loops in the background
		/// (and defers some work until the window is focused again), so blocking there just hangs the call
		/// until the editor is clicked. The work goes on; the answer says it is pending.
		/// </summary>
		private const double UNFOCUSED_GRACE_SECONDS = 10.0;

		/// <summary>Where the last operation is remembered â€” <see cref="SessionState"/> outlives a domain reload.</summary>
		private const string LAST_KEY = "nox.control.editor_reload.last";

		protected override async UniTask<IOutput> Run(IInput args) {
			// From this point the call may trigger a compilation: the hold is taken now (the guard
			// releases it once this answer is out) so Unity cannot reload the domain mid-response.
			ReloadGuard.HoldNow();

			var mode = (args.Get<string>("mode") ?? "all").Trim().ToLowerInvariant();
			var force = args.Has<bool>("force") && args.Get<bool>("force");
			var stopPlay = args.Has<bool>("stop_play") && args.Get<bool>("stop_play");
			var allowInPlay = args.Has<bool>("allow_recompile_in_play") && args.Get<bool>("allow_recompile_in_play");
			var timeout = args.Has<double>("timeout") ? args.Get<double>("timeout") : 300.0;

			if (mode is not ("assets" or "scripts" or "domain" or "all" or "status"))
				return OperatorOutput.Error($"unknown mode '{mode}' (assets, scripts, domain, all, status).");

			if (mode == "status")
				return Status();

			// Play mode: by default Unity postpones script compilation until Play stops, and the asset pipeline
			// crawls while the game runs — waiting there would hang the call until the client gives up, which
			// ends the discussion. Two explicit opt-ins instead: leave Play (stop_play), or let Unity compile
			// during Play (allow_recompile_in_play — the domain reloads and the game session restarts).
			var compileInPlay = false;

			if (EditorApplication.isPlaying && (mode is "scripts" or "all" or "domain")) {
				if (stopPlay) {
					// delayCall: the answer is written first, then the transition disposes this very server.
					EditorApplication.delayCall += () => EditorApplication.isPlaying = false;

					Logger.Log("editor_reload: leaving Play mode to compile the pending scripts.", tag: nameof(EditorReloadOperator));

					return OperatorOutput.Ok(new {
						mode,
						playing = true,
						stopped = true,
						note = "Leaving Play mode: Unity compiles the pending scripts and reloads the domain, so this "
							+ "MCP server is unavailable for a few seconds. Wait and retry; do not call another tool "
							+ "before it answers again."
					});
				}

				if (!allowInPlay)
					return OperatorOutput.Ok(new {
						mode,
						playing = true,
						stopped = false,
						note = "Play mode is running and Unity is set to recompile only once it stops, so nothing was "
							+ "imported or compiled. Call again with allow_recompile_in_play:true to compile now (Unity "
							+ "switches to 'Recompile And Continue Playing': the domain reloads and the game session "
							+ "restarts, the MCP server is unavailable during the reload), or with stop_play:true to leave "
							+ "Play mode first."
					});

				ReloadGuard.AllowCompilingDuringPlay();
				compileInPlay = true;

				Logger.Log("editor_reload: compiling during Play mode (the game session will restart).", tag: nameof(EditorReloadOperator));
			}

			var operations = new List<string>();
			var watch = Stopwatch.StartNew();
			var importMs = 0.0;
			var timedOut = false;
			var pending = false;

			//  1. Assets
			// Refresh() imports what changed on disk and requests the compilation of the scripts it saw
			// changing â€” that compilation is deferred by the reload guard, so the import itself can be
			// awaited safely (only isUpdating, i.e. the post-processors, has to be watched).
			if (mode is "assets" or "all") {
				Stream("log", force ? "Importing assets (forced)..." : "Importing the changed assets...");

				var step = Stopwatch.StartNew();

				// ForceSynchronousImport: the import is over when Refresh returns, so this step does not depend
				// on the editor loop ticking while the window is not focused.
				var options = ImportAssetOptions.ForceSynchronousImport;
				if (force)
					options |= ImportAssetOptions.ForceUpdate;

				AssetDatabase.Refresh(options);

				if (await WaitAsync(() => !EditorApplication.isUpdating, timeout)) {
					importMs = step.ElapsedMilliseconds;
					operations.Add($"import: {importMs:0} ms");
				} else {
					timedOut = true;
					operations.Add("import: timeout");
				}
			}

			//  2. Scripts / domain reload
			// The import above requested the compilation of the scripts it saw changing; it can be awaited
			// because the hold taken at the start of the call defers the reload that follows it, not the
			// compilation itself (measured: isCompiling does become true while the hold is taken).
			var compiled = false;
			var compileMs = 0.0;
			string reload = null;

			if (mode is "scripts" or "all") {
				var step = Stopwatch.StartNew();

				// Unity throttles its loops — and defers some work — while the window is not focused: waiting
				// there hangs the call until the editor is clicked. The polling nudges Unity, but the wait stays
				// bounded so the call always answers (with "pending" when the window is unfocused).
				var unfocused = !EditorApplication.isFocused;
				var budget = unfocused ? Math.Min(timeout, UNFOCUSED_GRACE_SECONDS) : timeout;

				// A compilation does not start within the same frame as the import: give it a moment.
				if (await WaitAsync(() => EditorApplication.isCompiling, COMPILE_START_GRACE_SECONDS)) {
					Stream("log", "Compiling...");
					compiled = true;

					if (await WaitAsync(() => !EditorApplication.isCompiling && !EditorApplication.isUpdating, budget))
						operations.Add($"compile: {step.ElapsedMilliseconds:0} ms");
					else if (!EditorApplication.isFocused) {
						pending = true;
						operations.Add("compile: pending (editor unfocused, keeps compiling in the background)");
					} else {
						timedOut = true;
						operations.Add("compile: timeout");
					}

					compileMs = step.ElapsedMilliseconds;

					// Unity reloads the domain right after a compilation: the hold keeps it back until
					// this answer is out, then the reload goes through at once (explicit request).
					reload = compileInPlay
						? "deferred: runs as soon as this answer is sent (the game session restarts)"
						: "deferred: runs as soon as this answer is sent";
				} else
					operations.Add("compile: nothing to compile");

				// The reload Unity schedules after this compilation must not wait for the idle window:
				// the user asked for it, it has to happen now.
				if (compiled)
					ReloadGuard.AllowReloadAfterAnswer();
			}

			if (mode == "domain") {
				if (compileInPlay) {
					// The guard never holds in Play mode: ask for the reload directly, once the answer is out.
					EditorApplication.delayCall += () => EditorUtility.RequestScriptReload();
					reload = "queued: runs as soon as this answer is sent (the game session restarts)";
				} else {
					ReloadGuard.RequestReloadWhenIdle();
					reload = "queued: runs as soon as this answer is sent";
				}
			}

			var report = new {
				mode,
				imported = importMs > 0,
				import_ms = Math.Round(importMs, 1),
				compiled,
				compile_ms = Math.Round(compileMs, 1),
				reload,
				compile_failed = EditorUtility.scriptCompilationFailed,
				timed_out = timedOut,
				pending,
				duration_ms = Math.Round(watch.Elapsed.TotalMilliseconds, 1),
				operations
			};

			// Remembered in SessionState: the domain reload that follows wipes the static state, and the
			// client asks mode=status afterwards to know whether the operation went through.
			SessionState.SetString(LAST_KEY, JsonConvert.SerializeObject(new {
				mode,
				operations,
				compiled,
				reload,
				pending,
				at = DateTime.UtcNow.ToString("o")
			}));

			Logger.Log(
				$"editor_reload ({mode}): {string.Join(", ", operations)}"
				+ (reload == null ? "" : " Â· reload deferred"),
				tag: nameof(EditorReloadOperator)
			);

			return OperatorOutput.Ok(report);
		}

		/// <summary>What ran last (survives the domain reload) plus the current editor state.</summary>
		private static IOutput Status() {
			var raw = SessionState.GetString(LAST_KEY, null);

			JToken last = null;
			double? age = null;

			if (!string.IsNullOrEmpty(raw)) {
				try {
					var entry = JObject.Parse(raw);
					last = entry;

					var at = entry["at"]?.ToString();
					if (DateTime.TryParse(at, null, System.Globalization.DateTimeStyles.RoundtripKind, out var time))
						age = Math.Round((DateTime.UtcNow - time).TotalSeconds, 1);
				} catch {
					// A malformed entry only costs the detail, not the status.
				}
			}

			return OperatorOutput.Ok(new {
				last = last,
				last_age_s = age,
				compiling = EditorApplication.isCompiling,
				updating = EditorApplication.isUpdating,
				compile_failed = EditorUtility.scriptCompilationFailed,
				requests_in_flight = ControlServer.InFlightRequests
			});
		}

		/// <summary>
		/// Resolves on the main thread as soon as <paramref name="condition"/> is true, or when
		/// <paramref name="timeoutSeconds"/> elapses (unsatisfied condition â‡’ <c>false</c>).
		/// <para>
		/// The condition is evaluated from <see cref="EditorApplication.update"/> (main thread) and the
		/// completion source is completed from there too, so the awaiting continuation stays on the main
		/// thread â€” awaiting a <c>Task</c> would come back on a pool thread, where Unity APIs throw.
		/// </para>
		/// </summary>
		private static UniTask<bool> WaitAsync(Func<bool> condition, double timeoutSeconds) {
			if (condition())
				return UniTask.FromResult(true);

			var completion = new UniTaskCompletionSource<bool>();
			var deadline = EditorApplication.timeSinceStartup + Math.Max(0.1, timeoutSeconds);

			EditorApplication.CallbackFunction tick = null;
			tick = () => {
				// Unity slows its loops down when the window is not focused: nudging the player loop keeps the
				// continuation and Unity's own work moving without the editor having to be clicked.
				EditorApplication.QueuePlayerLoopUpdate();

				if (condition()) {
					EditorApplication.update -= tick;
					completion.TrySetResult(true);
					return;
				}

				if (EditorApplication.timeSinceStartup < deadline)
					return;

				EditorApplication.update -= tick;
				completion.TrySetResult(false);
			};

			EditorApplication.update += tick;
			return completion.Task;
		}
	}
}

