#if UNITY_EDITOR
using System;
using UnityEditor;
using Cysharp.Threading.Tasks;
using Nox.CCK.Control;
using Nox.Control.Runtime.Server;

namespace Nox.Control.Runtime.Handlers {
	/// <summary>
	/// Works in both Editor and builds.
	/// In Editor: returns <c>EditorApplication.isPlaying</c>.
	/// In builds: always <c>true</c> (the game is always running).
	/// </summary>
	public class EditorGetPlayState : IOperator {
		public string Name => "editor_get_play_state";
		public string Description => "Check if the game is currently running.";
		public string[] RequiredPermissions => new[] { "editor:control" };
		public ISchema Schema => new InputSchema();

		public async UniTask<IOutput> Execute(IInput _) {
			await UniTask.SwitchToMainThread();
			return OperatorOutput.Ok(new {
				playing = EditorApplication.isPlaying
			});
		}
	}

	public class EditorPlay : IOperator {
		public string Name => "editor_play";
		public string Description
			=> "Enter Unity Play mode. "
			 + "The transition disposes and re-creates the mods, so this MCP server is unavailable for the "
			 + "duration of the reload (longer when a compilation is pending): do NOT call another tool "
			 + "until it answers again, retry the call with a delay instead.";
		public string[] RequiredPermissions => new[] { "editor:control" };
		public ISchema Schema => new InputSchema();

		public async UniTask<IOutput> Execute(IInput _) {
			await UniTask.SwitchToMainThread();

			var scheduled = !EditorApplication.isPlaying;
			if (scheduled)
				PlayModeScheduler.Schedule(true);

			return OperatorOutput.Ok(new {
				playing = EditorApplication.isPlaying,
				scheduled,
				note = scheduled ? PlayModeScheduler.UNAVAILABLE_NOTE : null
			});
		}
	}

	public class EditorStop : IOperator {
		public string Name => "editor_stop";
		public string Description
			=> "Exit Unity Play mode. "
			 + "The transition disposes and re-creates the mods (and Unity compiles the scripts changed "
			 + "during play mode), so this MCP server is unavailable for the duration of the reload: do NOT "
			 + "call another tool until it answers again, retry the call with a delay instead.";
		public string[] RequiredPermissions => new[] { "editor:control" };
		public ISchema Schema => new InputSchema();

		public async UniTask<IOutput> Execute(IInput _) {
			await UniTask.SwitchToMainThread();

			var scheduled = EditorApplication.isPlaying;
			if (scheduled)
				PlayModeScheduler.Schedule(false);

			return OperatorOutput.Ok(new {
				playing = EditorApplication.isPlaying,
				scheduled,
				note = scheduled ? PlayModeScheduler.UNAVAILABLE_NOTE : null
			});
		}
	}

	/// <summary>
	/// Changes the play mode on the next editor tick instead of from inside the operator.
	/// <para>
	/// Entering or leaving play mode disposes the mods — and with them the MCP server — then reloads the
	/// domain when a compilation is pending. Any request issued while it is down finds no server at all:
	/// the client reports the call as cancelled and the agent turn ends on it. Scheduling the transition
	/// with <see cref="EditorApplication.delayCall"/> at least lets the JSON-RPC response of this call be
	/// written (and the socket flushed) before the server goes away, and the tool result tells the caller
	/// to wait for the server to answer again instead of calling right away.
	/// </para>
	/// </summary>
	internal static class PlayModeScheduler {
		/// <summary>Explains the outage to the client, so it retries instead of ending the turn.</summary>
		internal const string UNAVAILABLE_NOTE =
			"The MCP server is unavailable until Unity finishes the transition (mods disposed, scripts "
			+ "recompiled, domain reloaded): wait and retry instead of calling another tool.";

		/// <summary>Client silence required before the transition: a model calls back a couple of seconds after an answer.</summary>
		private const double QUIET_SECONDS = 3.0;

		/// <summary>Never postpone the transition longer than this, whatever the client keeps doing.</summary>
		private const double MAX_DEFER_SECONDS = 30.0;

		/// <summary>
		/// Changes the play mode on a later editor tick, once the MCP client has been quiet for a moment.
		/// <para>
		/// The transition disposes the mods — and with them this server — then Unity recompiles and reloads
		/// the domain: a call issued right after this one finds nothing listening and the client cancels the
		/// whole turn. Waiting for silence costs a few seconds and lets the follow-up call ("is it playing
		/// now?") be answered before the endpoint disappears.
		/// </para>
		/// </summary>
		internal static void Schedule(bool playing) {
			var deadline = EditorApplication.timeSinceStartup + MAX_DEFER_SECONDS;

			EditorApplication.CallbackFunction tick = null;
			tick = () => {
				if (EditorApplication.isPlaying == playing) {
					EditorApplication.update -= tick;
					return;
				}

				var quiet = (DateTime.UtcNow - ControlServer.LastActivityUtc).TotalSeconds >= QUIET_SECONDS;
				if (!quiet && EditorApplication.timeSinceStartup < deadline)
					return;

				EditorApplication.update -= tick;
				EditorApplication.isPlaying = playing;
			};

			EditorApplication.update += tick;
		}
	}

}
#endif
