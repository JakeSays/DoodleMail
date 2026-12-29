// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.ServerSentEvents;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using static DoodleMail.Desktop.ChatGPTAccounts;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Reports a ChatGPT failure without exposing server messages, credentials or prompts.
	/// </summary>
	internal sealed class ChatGPTException : Exception
	{
		/// <summary>
		/// Creates a user-facing error with an optional machine-readable recovery code.
		/// </summary>
		internal ChatGPTException (string message, string? code = null) : base (message)
		{
			Code = code;
		}

		/// <summary>
		/// Gets the OAuth or Responses error code, when supplied.
		/// </summary>
		internal string? Code { get; }

		/// <summary>
		/// Maps OAuth, admission and streamed errors to the same recovery actions.
		/// </summary>
		internal static ChatGPTException FromResponse (HttpResponseMessage response, JsonElement body)
		{
			var error = body.ValueKind == JsonValueKind.Object && body.TryGetProperty ("error", out var nested) ? nested : body;
			var code = error.ValueKind == JsonValueKind.String ? error.GetString () : Text (error, "code");
			var message = code switch {
				"subscription_sharing_usage_limit_exceeded" => Localization.Settings.ScoutChatGPTLimit,
				"subscription_sharing_user_not_eligible" => Localization.Settings.ScoutChatGPTIneligible,
				"subscription_sharing_unsupported_capability" => Localization.Settings.ScoutChatGPTUnsupported,
				"subscription_sharing_invalid_user" or "invalid_grant" or "invalid_refresh_token" or "token_expired" or
					"refresh_token_expired" or "refresh_token_invalidated" or "refresh_token_reused" => Localization.Settings.ScoutChatGPTSignIn,
				_ when response.StatusCode == HttpStatusCode.Unauthorized => Localization.Settings.ScoutChatGPTSignIn,
				_ when response.StatusCode == HttpStatusCode.Forbidden => Localization.Settings.ScoutChatGPTPolicy,
				_ when response.StatusCode == HttpStatusCode.TooManyRequests => Localization.Settings.ScoutChatGPTLimit,
				_ => Localization.Settings.ScoutChatGPTUnavailable
			};
			var failure = new ChatGPTException (message, code);

			failure.Data["status"] = (int) response.StatusCode;
			failure.Data["shape"] = Text (body, "detail") != null ? "detail" : error.ValueKind.ToString ();
			failure.Data["param"] = Text (error, "param");

			if (response.Headers.TryGetValues ("x-request-id", out var values))
				failure.Data["requestId"] = values.FirstOrDefault ();

			return failure;
		}

		/// <summary>
		/// Identifies expected transport, authorization, protocol and local credential failures.
		/// </summary>
		internal static bool IsExpected (Exception error) => error is ChatGPTException or IOException or UnauthorizedAccessException or
			CryptographicException or HttpRequestException or HttpListenerException or SocketException or JsonException or
			InvalidOperationException or FormatException;

		/// <summary>
		/// Returns safe recovery guidance for a failed ChatGPT operation.
		/// </summary>
		internal static string Describe (Exception error) => error switch {
			ChatGPTException => error.Message,
			CryptographicException or UnauthorizedAccessException => Localization.Settings.ScoutChatGPTStorage,
			_ => Localization.Settings.ScoutChatGPTUnavailable
		};
	}

	/// <summary>
	/// Shows the catalog label while sending only its slug to the Responses API.
	/// </summary>
	internal sealed record ChatGPTModel (string Slug, string Name)
	{
		/// <summary>
		/// Gets whether the catalog includes low among this model's reasoning levels.
		/// </summary>
		internal bool SupportsLowEffort { get; init; }

		/// <summary>
		/// Returns the account-specific display name.
		/// </summary>
		public override string ToString () => Name;
	}

	/// <summary>
	/// Sends stateless ChatGPT plan requests without API keys, server-side history or hosted tools.
	/// </summary>
	internal sealed class ChatGPTClient
	{
		readonly ChatGPTAccounts accounts;

		/// <summary>
		/// Borrows the selected installation's grant manager and HTTP transport.
		/// </summary>
		internal ChatGPTClient (ChatGPTAccounts accounts)
		{
			this.accounts = accounts;
		}

		async Task<HttpResponseMessage> SendAsync (Guid account, JsonObject? body, CancellationToken cancellationToken)
		{
			using var request = body == null ? new HttpRequestMessage (HttpMethod.Get, Resource + "/models") :
				new HttpRequestMessage (HttpMethod.Post, Resource + "/responses") {
					Content = new StringContent (body.ToJsonString (), Encoding.UTF8, "application/json")
				};
			var access = await accounts.AccessAsync (account, cancellationToken);

			request.Headers.Authorization = new AuthenticationHeaderValue ("Bearer", access);

			var response = await accounts.Http.SendAsync (request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

			if (response.IsSuccessStatusCode)
				return response;

			using (response) {
				JsonElement error;

				try {
					await response.Content.LoadIntoBufferAsync (256 * 1024, cancellationToken);
					error = JsonElement.Parse (await response.Content.ReadAsByteArrayAsync (cancellationToken));
				} catch (JsonException) {
					throw ChatGPTException.FromResponse (response, default);
				}

				throw ChatGPTException.FromResponse (response, error);
			}
		}

		/// <summary>
		/// Gets just the models listed for this account in server order, without running inference.
		/// </summary>
		internal async Task<ChatGPTModel[]> ListModelsAsync (Guid account, CancellationToken cancellationToken)
		{
			using var stop = CancellationTokenSource.CreateLinkedTokenSource (cancellationToken);

			stop.CancelAfter (TimeSpan.FromSeconds (60));

			using var response = await SendAsync (account, null, stop.Token);

			await response.Content.LoadIntoBufferAsync (1024 * 1024, stop.Token);

			var root = JsonElement.Parse (await response.Content.ReadAsByteArrayAsync (stop.Token));

			if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty ("models", out var models) || models.ValueKind != JsonValueKind.Array)
				throw new JsonException ();

			return models.EnumerateArray ().Where (item => Text (item, "visibility") == "list")
				.Select (item => new ChatGPTModel (Required (item, "slug"), Required (item, "display_name")) {
					SupportsLowEffort = item.TryGetProperty ("supported_reasoning_levels", out var levels) &&
						levels.ValueKind == JsonValueKind.Array && levels.EnumerateArray ().Any (level => Text (level, "effort") == "low")
				}).ToArray ();
		}

		static JsonArray MailNamespace ()
		{
			var functions = new JsonArray ();

			foreach (var tool in ScoutMailTools.Definitions) {
				functions.Add ((JsonNode) new JsonObject {
					["type"] = "function", ["name"] = tool.Name, ["description"] = tool.Description,
					["strict"] = false, ["parameters"] = JsonNode.Parse (tool.Schema)
				});
			}

			return new JsonArray (new JsonObject {
				["type"] = "namespace", ["name"] = "mail", ["description"] = "Read-only access to selected cached mail.", ["tools"] = functions
			});
		}

		static async Task<JsonElement> ReadCompletedAsync (HttpResponseMessage response, ScoutSummaryProgress? progress, CancellationToken cancellationToken)
		{
			using var stream = await response.Content.ReadAsStreamAsync (cancellationToken);
			var parser = SseParser.Create (stream);

			await foreach (var item in parser.EnumerateAsync (cancellationToken)) {
				var data = JsonElement.Parse (item.Data);
				var result = data.ValueKind == JsonValueKind.Object && data.TryGetProperty ("response", out var nested) ? nested : data;

				switch (Required (data, "type")) {
				case "response.output_text.delta":
					progress?.Report (Text (data, "delta") ?? throw new JsonException ());
					break;
				case "response.completed":
					if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty ("output", out var output) || output.ValueKind != JsonValueKind.Array)
						throw new JsonException ();
					return output;
				case "response.failed":
				case "response.incomplete":
				case "error":
					throw ChatGPTException.FromResponse (response, result);
				}
			}

			throw new ChatGPTException (Localization.Settings.ScoutChatGPTIncomplete);
		}

		static string Answer (JsonElement output)
		{
			var text = new StringBuilder ();

			foreach (var item in output.EnumerateArray ()) {
				if (Text (item, "type") != "message" || Text (item, "role") != "assistant" ||
					!item.TryGetProperty ("content", out var content) || content.ValueKind != JsonValueKind.Array)
					continue;

				foreach (var part in content.EnumerateArray ()) {
					if (Text (part, "type") == "output_text")
						text.AppendLine (Required (part, "text"));
					else if (Text (part, "type") == "refusal")
						text.AppendLine (Required (part, "refusal"));
				}
			}

			return text.ToString ().Trim () is { Length: > 0 } answer ? answer : throw new JsonException ();
		}

		static async Task<JsonNode> CallAsync (ScoutMailTools tools, JsonElement call, CancellationToken cancellationToken)
		{
			var id = Required (call, "call_id");
			var name = Required (call, "name");
			var json = JsonElement.Parse (Required (call, "arguments"));
			var args = new Dictionary<string, object?> (StringComparer.Ordinal);

			if (Text (call, "namespace") != "mail" || name is not ("search_mail" or "read_mail") || json.ValueKind != JsonValueKind.Object)
				throw new JsonException ();

			foreach (var field in json.EnumerateObject ()) {
				if (!args.TryAdd (field.Name, field.Value))
					throw new JsonException ();
			}

			var result = await tools.InvokeAsync (name, args, cancellationToken);

			return new JsonObject { ["type"] = "function_call_output", ["call_id"] = id, ["output"] = result };
		}

		/// <summary>
		/// Sends a snapshot of completed turns and approved context. Only a terminal success
		/// returns an answer; streamed summary text is provisional.
		/// </summary>
		/// <remarks>
		/// Only an initial My mail question receives tools. Each continuation includes the complete local transcript
		/// and rechecks the selected grant. Partial answers and failed calls never enter Scout's history.
		/// </remarks>
		internal async Task<string> CompleteAsync (ScoutConnection selection, IReadOnlyList<(string Prompt, string Reply)> history,
			string prompt, ScoutMail? mail, ScoutMailTools? tools, CancellationToken cancellationToken, ScoutSummaryProgress? progress = null)
		{
			if (!selection.IsConfigured || selection.ChatGPTAccount is not { } id || (tools != null && (mail != null || history.Count != 0)))
				throw new ChatGPTException (Localization.Settings.ScoutChatGPTSignIn);

			using var stop = CancellationTokenSource.CreateLinkedTokenSource (cancellationToken);
			var input = OpenAIChatClient.Messages (history, prompt, mail);
			var body = new JsonObject { ["model"] = selection.Model, ["input"] = input, ["store"] = false, ["stream"] = true };
			int remaining = 7;

			stop.CancelAfter (TimeSpan.FromMinutes (2));

			if (progress?.LowEffort == true)
				body["reasoning"] = new JsonObject { ["effort"] = "low" };

			if (mail != null) {
				body["instructions"] = input[0]!["content"]!.GetValue<string> ();
				input.RemoveAt (0);
			} else if (tools != null) {
				body["instructions"] = ScoutMailTools.Instructions;
				body["tools"] = MailNamespace ();
				body["include"] = new JsonArray ("reasoning.encrypted_content");
			}

			progress?.Timing.Mark ("chatgpt.request");
			while (true) {
				using var response = await SendAsync (id, body, stop.Token);

				progress?.Timing.Mark ("chatgpt.headers");
				var output = await ReadCompletedAsync (response, progress, stop.Token);
				var calls = output.EnumerateArray ().Where (item => Text (item, "type") == "function_call").ToArray ();

				stop.Token.ThrowIfCancellationRequested ();

				if (calls.Length == 0)
					return Answer (output);

				if (tools == null || calls.Length > remaining)
					throw new ChatGPTException (Localization.Settings.ScoutChatGPTUnsupported);

				remaining -= calls.Length;

				foreach (var item in output.EnumerateArray ()) {
					if (Text (item, "type") is not ("message" or "function_call" or "reasoning"))
						throw new JsonException ();

					input.Add (JsonNode.Parse (item.GetRawText ()));
				}

				foreach (var call in calls)
					input.Add (await CallAsync (tools, call, stop.Token));

				if (remaining == 0)
					body.Remove ("tools");
			}
		}
	}
}
