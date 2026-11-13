using Nox.Control.Runtime;
using Nox.Control.Runtime.Server;
using UnityEditor;
using Logger = Nox.CCK.Utils.Logger;

namespace Nox.Control.Editor {
	/// <summary>
	/// Defers the domain reload while the control server is answering an HTTP request.
	///
	/// <para>
	/// A reload tears the whole scripting domain down, so a request still in flight (MCP tool call,
	/// REST operator) loses its socket before the response is written: the client — VS Code Copilot
	/// Chat among others — then reports the call as cancelled and the answer is lost.
	/// </para>
	///
	/// <para>
	/// The guard polls <see cref="ControlServer.InFlightRequests"/> from the editor update loop: while
	/// it is not zero, <see cref="EditorApplication.LockReloadAssemblies"/> holds the reload back. It
	/// keeps holding for <c>settings.control.reload_idle_seconds</c> after the last request, because a
	/// client calls back a couple of seconds after each answer and a reload in that silence cancels the
	/// whole agent turn. A single hold never exceeds <see cref="MAX_HOLD_SECONDS"/>, and once that cap is
	/// reached the guard stops holding until the client has been quiet again — a project must never be
	/// prevented from compiling forever.
	/// </para>
	/// </summary>
	[InitializeOnLoad]
	internal static class ReloadGuard {
		/// <summary>Hard cap of a single hold: past it, the project compiles even if a client is active.</summary>
		private const double MAX_HOLD_SECONDS = 120.0;

		/// <summary>How long the lock stays out of the way after a reload was let through.</summary>
		private const double NO_HOLD_SECONDS = 15.0;

		/// <summary>Minimum hold worth reporting, to keep the console quiet during normal use.</summary>
		private const double REPORT_SECONDS = 1.0;

		private static bool _locked;
		private static double _lockedAt;
		private static double _acquiredAt;

		/// <summary>When the client last called (editor time): the idle window starts from there.</summary>
		private static double _lastRequestAt = double.NegativeInfinity;

		/// <summary>Set when a hold timed out: the remaining requests of the burst are not held back.</summary>
		private static bool _holdExpired;

		/// <summary>Set by <see cref="RequestReloadWhenIdle"/>: reload once nothing is in flight.</summary>
		private static bool _reloadWhenIdle;

		/// <summary>
		/// Set by <see cref="AllowReloadAfterAnswer"/>: the reload Unity schedules on its own (after the
		/// compilation an operator asked for) must not wait for the idle window either.
		/// </summary>
		private static bool _allowReloadAfterAnswer;

		/// <summary>
		/// Editor time before which the lock must not be taken again. Unity shows "Reloading Domain (busy for
		/// Xs)" while a reload waits for <see cref="EditorApplication.LockReloadAssemblies"/>: re-locking one
		/// frame after letting a reload through would freeze the editor until the hold cap.
		/// </summary>
		private static double _noHoldBefore = double.NegativeInfinity;

		static ReloadGuard() {
			AssemblyReloadEvents.beforeAssemblyReload -= OnBeforeAssemblyReload;
			AssemblyReloadEvents.beforeAssemblyReload += OnBeforeAssemblyReload;
			EditorApplication.quitting -= OnQuitting;
			EditorApplication.quitting += OnQuitting;
			EditorApplication.update -= Update;
			EditorApplication.update += Update;

			// A compilation requested during Play may reload the domain before the preference is put back:
			// restore the user's setting as soon as the new domain is up.
			RestoreCompileDuringPlay();
		}

		/// <summary>Editor update tick: hold the reload while a request runs, then while the client is still active.</summary>
		private static void Update() {
			var now = EditorApplication.timeSinceStartup;
			var inFlight = ControlServer.InFlightRequests;

			// The temporary "compile in Play" preference goes back as soon as the compilation is over.
			if (_playPrefChanged && (!EditorApplication.isCompiling || now > _playPrefDeadline))
				RestoreCompileDuringPlay();

			// Every request restarts the idle window: the client is clearly still working.
			if (inFlight > 0) {
				_lastRequestAt = now;
				_lockedAt = now;
			}

			// "quiet" = the client has not called for the whole idle window: a reload from now on has a
			// good chance of not landing in the middle of a turn.
			var quiet = now - _lastRequestAt >= ControlConfigs.ReloadIdleSeconds;

			// Play mode: never hold anything. Unity postpones its own reload until Play stops, a transition
			// stops the update loop (a hold there would never be released), and holding back the compilation
			// of a game that is running is the opposite of what the user wants — the editor must stay
			// responsive and compile when Unity decides to.
			if (EditorApplication.isPlayingOrWillChangePlaymode) {
				if (_locked)
					Release();

				if (inFlight == 0)
					_holdExpired = false;

				return;
			}

			// Work asked by an operator (editor_reload): it is an explicit command, so it goes through as soon
			// as the answer is out — not after the idle window of an incidental reload.
			if (inFlight == 0) {
				if (_allowReloadAfterAnswer) {
					_allowReloadAfterAnswer = false;
					_holdExpired = true;
					_noHoldBefore = now + NO_HOLD_SECONDS;
					Release();
					return;
				}

				if (_reloadWhenIdle) {
					_reloadWhenIdle = false;
					_holdExpired = true;
					_noHoldBefore = now + NO_HOLD_SECONDS;
					Release();
					Logger.Log("Reloading the scripting domain (requested).", tag: nameof(ReloadGuard));
					EditorUtility.RequestScriptReload();
					return;
				}
			}

			// A reload was just let through: stay out of its way until it has happened.
			if (now < _noHoldBefore)
				return;

			if (inFlight > 0 || !quiet) {
				if (_locked) {
					// Importing or compiling: Unity cannot reload right now, so the time spent there is not
					// held against the budget — a big re-import must not cost the answer of the call.
					if (EditorApplication.isCompiling || EditorApplication.isUpdating) {
						_lockedAt = now;
						return;
					}

					var held = now - _acquiredAt;
					if (held <= MAX_HOLD_SECONDS)
						return;

					// Never let a hold starve the project: past the cap the reload goes through, and the
					// guard stops holding until the client has been quiet again.
					Logger.LogWarning(
						$"Domain reload held back for {held:0}s: releasing it so Unity can reload.",
						tag: nameof(ReloadGuard)
					);
					_holdExpired = true;
					Release();
					return;
				}

				if (_holdExpired || !ControlConfigs.KeepAliveDuringReload)
					return;

				// Too late to help: the reload is already under way.
				if (EditorApplication.isCompiling || EditorApplication.isUpdating)
					return;

				Acquire();
				return;
			}

			// The client has been quiet for the whole window: the next burst may be held again.
			if (now >= _noHoldBefore)
				_holdExpired = false;

			if (_locked)
				Release();
		}

		/// <summary>
		/// Takes the hold right away, on the main thread.
		/// <para>
		/// The update loop only gives a tick between two frames: an operator that runs main-thread code
		/// immediately (a snippet that triggers a compile, an asset refresh) would otherwise get its
		/// domain reloaded before the guard ever runs. Called from the operator dispatch, which is
		/// already on the main thread.
		/// </para>
		/// </summary>
		internal static void HoldNow() {
			// Play mode: Unity postpones its own reload until it stops, and holding the lock there would
			// block the compilation of a game that is running.
			if (EditorApplication.isPlayingOrWillChangePlaymode) return;

			if (_locked) return;

			// A reload was just let through: taking the hold again here would freeze Unity on
			// "Reloading Domain (busy for Xs)" until the cap.
			if (EditorApplication.timeSinceStartup < _noHoldBefore) return;

			_holdExpired = false;
			Acquire();
		}

		/// <summary>
		/// Requests a domain reload once the in-flight requests have been answered — the caller's own
		/// response is then out, so the call is not reported as cancelled by the client.
		/// <para>
		/// Explicit command: it does not wait for the idle window (which exists to protect the client from
		/// <i>incidental</i> reloads). The tool result tells the caller the endpoint goes away for a moment.
		/// </para>
		/// </summary>
		internal static void RequestReloadWhenIdle()
			=> _reloadWhenIdle = true;

		/// <summary>
		/// Releases the hold as soon as the current answer is out, so the reload Unity scheduled after the
		/// compilation asked for by an operator happens immediately — without the idle window, which would
		/// make the user wait tens of seconds (or think nothing happened until they click the editor).
		/// </summary>
		internal static void AllowReloadAfterAnswer()
			=> _allowReloadAfterAnswer = true;

		/// <summary>
		/// Emergency release, for the "Reloading Domain (busy for Xs)" dialog: a reload waiting on a hold
		/// that nothing releases (a client stuck mid-call, a debugger pause) would freeze the editor.
		/// </summary>
		[MenuItem("Nox/Control/Unblock Domain Reload")]
		private static void UnblockDomainReload() {
			_reloadWhenIdle = false;
			_allowReloadAfterAnswer = false;
			_holdExpired = true;
			_noHoldBefore = EditorApplication.timeSinceStartup + 60.0;
			Release();

			Logger.Log("Domain reload unblocked (menu).", tag: nameof(ReloadGuard));
		}

		/// <summary>Editor preference deciding what Unity does with a script change while it is playing.</summary>
		private const string CompileDuringPlayPref = "ScriptCompilationDuringPlay";

		/// <summary>Where the user's value of that preference is kept while a compilation runs in Play.</summary>
		private const string CompileDuringPlayBackup = "nox.control.compile_during_play_backup";

		/// <summary>
		/// Lets Unity compile while it is playing (<c>Recompile And Continue Playing</c>): the assembly
		/// reload that follows restarts the game session inside Play, which is the only way to apply scripts
		/// without leaving Play. The preference the user chose is restored as soon as the compilation is over
		/// — or, if the reload wins, when the next domain loads.
		/// </summary>
		internal static void AllowCompilingDuringPlay() {
			if (SessionState.GetInt(CompileDuringPlayBackup, -1) < 0)
				SessionState.SetInt(CompileDuringPlayBackup, EditorPrefs.GetInt(CompileDuringPlayPref, 1));

			EditorPrefs.SetInt(CompileDuringPlayPref, 0); // 0 = Recompile And Continue Playing

			_playPrefChanged  = true;
			_playPrefDeadline = EditorApplication.timeSinceStartup + 120.0;
		}

		/// <summary>Puts the user's preference back (no-op when nothing was changed).</summary>
		internal static void RestoreCompileDuringPlay() {
			_playPrefChanged = false;

			var backup = SessionState.GetInt(CompileDuringPlayBackup, -1);
			if (backup < 0) return;

			EditorPrefs.SetInt(CompileDuringPlayPref, backup);
			SessionState.EraseInt(CompileDuringPlayBackup);
		}

		/// <summary>Editor time after which the Play-mode preference change is undone anyway.</summary>
		private static double _playPrefDeadline;

		/// <summary>True while the preference is temporarily set: avoids a SessionState read every tick.</summary>
		private static bool _playPrefChanged;

		private static void Acquire() {
			EditorApplication.LockReloadAssemblies();
			_locked = true;
			_lockedAt = EditorApplication.timeSinceStartup;
			_acquiredAt = _lockedAt;
		}

		/// <summary>Releases the hold, if any (main thread only, idempotent).</summary>
		private static void Release() {
			if (!_locked) return;

			var held = EditorApplication.timeSinceStartup - _lockedAt;
			_locked = false;
			EditorApplication.UnlockReloadAssemblies();

			// Only the visible cases are reported: a normal request holds the lock for a few frames.
			if (held > REPORT_SECONDS)
				Logger.Log(
					$"Domain reload deferred {held:0.0}s while the control server answered a request.",
					tag: nameof(ReloadGuard)
				);
		}

		/// <summary>
		/// The domain is going away regardless: make sure the lock never outlives this domain, or the
		/// next one would never recompile.
		/// </summary>
		private static void OnBeforeAssemblyReload()
			=> Release();

		private static void OnQuitting()
			=> Release();
	}
}
