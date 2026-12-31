// SPDX-License-Identifier: GPL-3.0-only

using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;

namespace DoodleMail.Desktop {
	/// <summary>
	/// A user-facing failure that never includes SDK output, prompts or message content.
	/// </summary>
	internal sealed class ScoutCopilotException : Exception
	{
		/// <summary>
		/// Describes a failure using a localized application message.
		/// </summary>
		internal ScoutCopilotException (string message) : base (message)
		{
		}
	}

	/// <summary>
	/// Identifies the signed-in GitHub account and the chat models offered to it.
	/// </summary>
	internal sealed record ScoutCopilotProfile (string Account, string[] Models)
	{
		/// <summary>
		/// Gets the models that explicitly allow low reasoning effort.
		/// </summary>
		internal HashSet<string> LowEffortModels { get; } = new HashSet<string> (StringComparer.Ordinal);
	}

	/// <summary>
	/// Runs isolated sessions in a private Copilot runtime without workspace, coding or MCP tools.
	/// </summary>
	internal static class ScoutCopilotClient
	{
		/// <summary>
		/// Checks the existing GitHub sign-in and lists models without creating a chat or sending mail.
		/// </summary>
		internal static Task<ScoutCopilotProfile> ConnectAsync (CancellationToken cancellationToken)
		{
			return RunAsync ((_, profile, _) => Task.FromResult (profile), cancellationToken);
		}

		static bool IsRuntimeError (Exception ex) => ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException or
			ArgumentException or JsonException or HttpRequestException or TimeoutException || ex.GetType ().Assembly == typeof (CopilotClient).Assembly;

		/// <summary>
		/// Owns a lazily started runtime. Only successful, tool-free summaries and reply suggestions
		/// keep it warm, after their session data has been deleted.
		/// </summary>
		internal sealed class Runtime
		{
			readonly SemaphoreSlim gate = new SemaphoreSlim (1, 1);
			DirectoryInfo? directory;
			CopilotClient? client;

			async Task CloseAsync ()
			{
				var previous = client;
				var root = directory;

				client = null;
				directory = null;

				try {
					if (previous != null)
						await previous.DisposeAsync ().ConfigureAwait (false);
				} finally {
					root?.Delete (true);
				}
			}

			/// <summary>
			/// Drains the current request before closing the process on provider changes or shutdown.
			/// </summary>
			internal async Task StopAsync ()
			{
				await gate.WaitAsync ().ConfigureAwait (false);

				try {
					if (client != null)
						await Task.Run (CloseAsync).ConfigureAwait (false);
				} catch (Exception ex) when (IsRuntimeError (ex)) {
					System.Diagnostics.Trace.TraceWarning ("Scout Copilot cleanup failed ({0}).", ex.GetType ().Name);
				} finally {
					gate.Release ();
				}
			}

			CopilotClient CreateClient ()
			{
				directory = Directory.CreateTempSubdirectory ("doodlemail-scout-");
				var workspace = directory.CreateSubdirectory ("workspace");
				var runtime = Path.Combine (AppContext.BaseDirectory, "runtimes", RuntimeInformation.RuntimeIdentifier, "native",
					OperatingSystem.IsWindows () ? "copilot-runtime.exe" : "copilot-runtime");

				return new CopilotClient (new CopilotClientOptions {
					Mode = CopilotClientMode.Empty,
					Runtime = RuntimeConnection.ForSpawnedStdio (path: runtime, workingDirectory: workspace.FullName, baseDirectory: directory.FullName),
					GitHub = new ClientGitHubOptions { UseLoggedInUser = true }
				});
			}

			/// <summary>
			/// Serializes requests and teardown. Cancellation and failures retire the process.
			/// </summary>
			/// <remarks>
			/// The callback borrows the client and receives whether it is warm. It must start a
			/// new client and remove all session data before returning successfully for reuse.
			/// </remarks>
			internal async Task<T> UseAsync<T> (Func<CopilotClient, bool, Task<T>> run, bool reuse, CancellationToken token)
			{
				await gate.WaitAsync (token).ConfigureAwait (false);

				try {
					return await Task.Run (async () => {
						bool keep = false;

						try {
							bool warm = client != null;
							var result = await run (client ??= CreateClient (), warm);

							token.ThrowIfCancellationRequested ();
							keep = reuse;
							return result;
						} finally {
							if (!keep)
								await CloseAsync ();
						}
					}, token).ConfigureAwait (false);
				} finally {
					gate.Release ();
				}
			}
		}

		static async Task<ScoutCopilotProfile> ProfileAsync (CopilotClient client, ActionTiming? timing, CancellationToken token)
		{
			var auth = await client.GetAuthStatusAsync (token);

			timing?.Mark ("copilot.auth");

			if (!auth.IsAuthenticated || string.IsNullOrWhiteSpace (auth.Login))
				throw new ScoutCopilotException (Localization.Settings.ScoutCopilotSignIn);

			var host = Uri.TryCreate (auth.Host, UriKind.Absolute, out var uri) ? uri.Host : auth.Host;
			var account = $"{auth.Login}@{host ?? "github.com"}";
#pragma warning disable MCPSDK001 // The high-level model list is cached for the lifetime of the client.
			var models = (await client.Rpc.Models.ListAsync (token)).Models;
			var available = models.Where (model => model.Utility != true && model.CustomModel == null &&
				(model.Provider == null || model.Provider.Kind == ModelProviderKind.Copilot) &&
				model.Policy?.State != ModelPolicyState.Disabled).ToArray ();
			var ids = available.Select (model => model.Id).Distinct (StringComparer.Ordinal).Order (StringComparer.Ordinal).ToArray ();
			var profile = new ScoutCopilotProfile (account, ids);

			foreach (var model in available) {
				if (model.Capabilities?.Supports?.ReasoningEffort == true && model.SupportedReasoningEfforts?.Contains ("low") == true)
					profile.LowEffortModels.Add (model.Id);
			}
#pragma warning restore MCPSDK001

			timing?.Mark ("copilot.models");

			return ids.Length > 0 ? profile : throw new ScoutCopilotException (Localization.Settings.ScoutCopilotNoModels);
		}

		static async Task<T> RunAsync<T> (Func<CopilotClient, ScoutCopilotProfile, CancellationToken, Task<T>> run,
			CancellationToken cancellationToken, Runtime? runtime = null, ScoutSummaryProgress? progress = null)
		{
			using var stop = CancellationTokenSource.CreateLinkedTokenSource (cancellationToken);
			var token = stop.Token;

			stop.CancelAfter (TimeSpan.FromSeconds (120));

			try {
				return await (runtime ?? new Runtime ()).UseAsync (async (client, warm) => {
					if (!warm)
						await client.StartAsync (token);

					progress?.Timing.Mark (warm ? "copilot.warm" : "copilot.started");
					var profile = await ProfileAsync (client, progress?.Timing, token);

					return await run (client, profile, token);
				}, runtime != null, token).ConfigureAwait (false);
			} catch (Exception ex) when (IsRuntimeError (ex)) {
				token.ThrowIfCancellationRequested ();
				System.Diagnostics.Trace.TraceWarning ("Scout Copilot request failed ({0}).", ex.GetType ().Name);
				throw new ScoutCopilotException (Localization.Settings.ScoutCopilotUnavailable);
			}
		}

		/// <summary>
		/// Rejects account changes and unavailable models before sending a prompt. No substitute is selected.
		/// </summary>
		internal static void Validate (ScoutConnection selection, ScoutCopilotProfile profile)
		{
			if (!selection.IsConfigured || !string.Equals (selection.CopilotAccount, profile.Account, StringComparison.OrdinalIgnoreCase))
				throw new ScoutCopilotException (Localization.Settings.ScoutCopilotAccountChanged);

			if (!profile.Models.Contains (selection.Model, StringComparer.Ordinal))
				throw new ScoutCopilotException (Localization.Settings.ScoutCopilotModelChanged);
		}

#pragma warning disable MCPSDK001 // The SDK's permission callback uses the experimental RPC decision type.
		static Task<PermissionDecision> AuthorizeAsync (PermissionRequest request, PermissionInvocation invocation, bool search)
		{
			bool allowed = search && request is PermissionRequestCustomTool { ToolName: "search_mail" or "read_mail" } &&
				invocation.HostAutoApprovalAllowed && !invocation.RequiresHumanApproval;

			return Task.FromResult (allowed ? PermissionDecision.ApproveOnce () : PermissionDecision.Reject ("Tool unavailable."));
		}
#pragma warning restore MCPSDK001

		/// <summary>
		/// Sends only the supplied chat snapshot. Only a first My mail question can use the caller's scoped tools.
		/// </summary>
		/// <remarks>
		/// The caller retains history and citations. Ordinary turns use a disposable runtime.
		/// A summary or reply suggestion can borrow a warm runtime but never a previous session or tools.
		/// </remarks>
		internal static Task<string> CompleteAsync (ScoutConnection selection, IReadOnlyList<(string Prompt, string Reply)> history,
			string prompt, ScoutMail? mail, ScoutMailTools? tools, CancellationToken cancellationToken,
			ScoutSummaryProgress? progress = null, Runtime? runtime = null)
		{
			bool canStream = mail is { Sources: null, IsConversation: false, Messages.Length: 1 } or
				{ Sources: null, IsConversation: true, DraftingReply: false, Messages.Length: > 0 };

			if ((runtime == null) != (progress == null) || (progress != null && (tools != null || history.Count != 0 || !canStream)))
				throw new InvalidOperationException ();

			var messages = OpenAIChatClient.Messages (history, prompt, mail);
			var instructions = "You are Scout, a chat assistant. Respond to the last user message in the supplied chat.";

			if (mail != null) {
				instructions += " " + messages[0]!["content"]!.GetValue<string> ();
				messages.RemoveAt (0);
			}

			return RunAsync (async (client, profile, token) => {
				Validate (selection, profile);

				var options = new CreateSessionOptions {
					Model = selection.Model,
					EnableConfigDiscovery = false,
					Instructions = new CreateSessionInstructionOptions { SkipCustomInstructions = true },
					SystemMessage = new SystemMessageConfig {
						Mode = SystemMessageMode.Replace, Content = tools == null ? instructions : ScoutMailTools.Instructions
					},
					State = new SessionStateOptions {
						EnableCrossSessionStore = false, SkipEmbeddingRetrieval = true,
						Memory = new Microsoft.Copilot.MemoryConfiguration { Enabled = false }
					},
					GitHub = new SessionGitHubOptions { TelemetryEnabled = false },
					Tools = tools?.Options (token) ?? new SessionToolOptions { AvailableTools = [] },
					Permissions = new SessionPermissionOptions { OnRequest = (request, context) => AuthorizeAsync (request, context, tools != null) },
					Execution = new SessionExecutionOptions { MaxToolTurns = tools == null ? 1u : 5u }
				};

				if (progress != null) {
					options.Events = new SessionEventOptions { Streaming = true };
					if (profile.LowEffortModels.Contains (selection.Model))
						options.Inference = new SessionInferenceOptions { ReasoningEffort = "low" };
				}

				string id, answer;

				await using (var session = await client.CreateSessionAsync (options, token)) {
					using var subscription = progress == null ? null : session.On<AssistantMessageDeltaEvent> (evt => progress.Report (evt.Data.DeltaContent));
					var input = tools != null ? "Search my mail for evidence to answer: " + prompt : messages.ToJsonString ();

					id = session.SessionId;
					progress?.Timing.Mark ("copilot.session");
					var reply = await session.SendAndWaitAsync (input, TimeSpan.FromSeconds (90), token);

					token.ThrowIfCancellationRequested ();
					answer = reply?.Data.Content?.Trim () is { Length: > 0 } text ? text :
						throw new ScoutCopilotException (Localization.Settings.ScoutCopilotUnavailable);
				}

				if (progress != null) {
					progress.Timing.Mark ("copilot.session-closed");
					await client.DeleteSessionAsync (id, token);
				}

				return answer;
			}, cancellationToken, runtime, progress);
		}
	}
}
