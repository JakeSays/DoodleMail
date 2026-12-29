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
	internal sealed record ScoutCopilotProfile (string Account, string[] Models);

	/// <summary>
	/// Runs a single request in a private Copilot runtime without workspace, coding or MCP tools.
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

		static async Task<T> RunAsync<T> (Func<CopilotClient, ScoutCopilotProfile, CancellationToken, Task<T>> run, CancellationToken cancellationToken)
		{
			using var stop = CancellationTokenSource.CreateLinkedTokenSource (cancellationToken);
			var token = stop.Token;

			stop.CancelAfter (TimeSpan.FromSeconds (120));

			try {
				return await Task.Run (async () => {
					var directory = Directory.CreateTempSubdirectory ("doodlemail-scout-");

					try {
						var workspace = directory.CreateSubdirectory ("workspace");
						var runtime = Path.Combine (AppContext.BaseDirectory, "runtimes", RuntimeInformation.RuntimeIdentifier, "native",
							OperatingSystem.IsWindows () ? "copilot-runtime.exe" : "copilot-runtime");
						await using var client = new CopilotClient (new CopilotClientOptions {
							Mode = CopilotClientMode.Empty,
							Runtime = RuntimeConnection.ForSpawnedStdio (path: runtime, workingDirectory: workspace.FullName, baseDirectory: directory.FullName),
							GitHub = new ClientGitHubOptions { UseLoggedInUser = true }
						});

						await client.StartAsync (token);
						var auth = await client.GetAuthStatusAsync (token);

						if (!auth.IsAuthenticated || string.IsNullOrWhiteSpace (auth.Login))
							throw new ScoutCopilotException (Localization.Settings.ScoutCopilotSignIn);

						var host = Uri.TryCreate (auth.Host, UriKind.Absolute, out var uri) ? uri.Host : auth.Host;
						var account = $"{auth.Login}@{host ?? "github.com"}";
						var models = await client.ListModelsAsync (token);
#pragma warning disable MCPSDK001 // The SDK exposes the backing provider through its experimental model catalog.
						var ids = models.Where (model => model.Utility != true && model.CustomModel == null &&
							(model.Provider == null || model.Provider.Kind == ModelProviderKind.Copilot) &&
							model.Policy?.State != ModelPolicyState.Disabled)
							.Select (model => model.Id).Distinct (StringComparer.Ordinal).Order (StringComparer.Ordinal).ToArray ();
#pragma warning restore MCPSDK001

						if (ids.Length == 0)
							throw new ScoutCopilotException (Localization.Settings.ScoutCopilotNoModels);

						return await run (client, new ScoutCopilotProfile (account, ids), token);
					} finally {
						directory.Delete (true);
					}
				}, token).ConfigureAwait (false);
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException or
				ArgumentException or JsonException or HttpRequestException or TimeoutException ||
				ex.GetType ().Assembly == typeof (CopilotClient).Assembly) {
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
		/// The caller retains history and citations. The runtime and its temporary state are discarded after each turn.
		/// </remarks>
		internal static Task<string> CompleteAsync (ScoutConnection selection, IReadOnlyList<(string Prompt, string Reply)> history,
			string prompt, ScoutMail? mail, ScoutMailTools? tools, CancellationToken cancellationToken)
		{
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
					State = new SessionStateOptions { EnableCrossSessionStore = false },
					GitHub = new SessionGitHubOptions { TelemetryEnabled = false },
					Tools = tools?.Options (token) ?? new SessionToolOptions { AvailableTools = [] },
					Permissions = new SessionPermissionOptions { OnRequest = (request, context) => AuthorizeAsync (request, context, tools != null) },
					Execution = new SessionExecutionOptions { MaxToolTurns = tools == null ? 1u : 5u }
				};

				await using var session = await client.CreateSessionAsync (options, token);
				var input = tools != null ? "Search my mail for evidence to answer: " + prompt : messages.ToJsonString ();
				var reply = await session.SendAndWaitAsync (input, TimeSpan.FromSeconds (90), token);

				token.ThrowIfCancellationRequested ();

				return reply?.Data.Content?.Trim () is { Length: > 0 } answer ? answer :
					throw new ScoutCopilotException (Localization.Settings.ScoutCopilotUnavailable);
			}, cancellationToken);
		}
	}
}
