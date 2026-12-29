// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.ServerSentEvents;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Reports Claude errors without exposing response bodies, prompts or credentials.
	/// </summary>
	internal sealed class ClaudeException : Exception
	{
		/// <summary>
		/// Creates a failure with localized recovery guidance.
		/// </summary>
		internal ClaudeException (string message) : base (message)
		{
		}

		/// <summary>
		/// Maps expected transport, protocol and credential failures to safe user-facing messages.
		/// </summary>
		internal static string? Describe (Exception error) => error switch {
			ClaudeException => error.Message,
			CryptographicException or UnauthorizedAccessException or FileNotFoundException or DirectoryNotFoundException => Localization.Settings.ScoutClaudeStorage,
			HttpRequestException or IOException or JsonException or InvalidOperationException or FormatException => Localization.Settings.ScoutClaudeUnavailable,
			_ => null
		};
	}

	/// <summary>
	/// Sends Claude Messages requests directly to Anthropic using one explicitly supplied workspace key.
	/// </summary>
	/// <remarks>
	/// No ambient CLI credentials, endpoint overrides or redirects are used. Each turn owns its tool transcript.
	/// </remarks>
	internal sealed class ClaudeClient
	{
		const string Resource = "https://api.anthropic.com/v1/";
		static readonly HttpClient client = new HttpClient (new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
		readonly HttpClient http;
		readonly string key;
		readonly HashSet<string> lowEffortModels = new HashSet<string> (StringComparer.Ordinal);

		/// <summary>
		/// Gets the models advertising low effort in the most recent catalog request.
		/// </summary>
		internal IReadOnlySet<string> LowEffortModels => lowEffortModels;

		/// <summary>
		/// Selects an API key without contacting Anthropic. An optional test transport remains caller-owned.
		/// </summary>
		internal ClaudeClient (string key, HttpClient? transport = null)
		{
			if (!ValidKey (key))
				throw new ClaudeException (Localization.Settings.ScoutClaudeEnterKey);

			this.key = key;
			http = transport ?? client;
		}

		/// <summary>
		/// Checks that the key fits a single HTTP header value without assuming a particular key prefix.
		/// </summary>
		internal static bool ValidKey (string key) => key.Length > 0 && key.All (c => c is >= '!' and <= '~');

		async Task<HttpResponseMessage> SendAsync (string path, JsonObject? body, CancellationToken cancellationToken)
		{
			using var request = new HttpRequestMessage (body == null ? HttpMethod.Get : HttpMethod.Post, Resource + path);

			request.Headers.Add ("x-api-key", key);
			request.Headers.Add ("anthropic-version", "2023-06-01");


			if (body != null)
				request.Content = new StringContent (body.ToJsonString (), Encoding.UTF8, "application/json");

			var response = await http.SendAsync (request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

			if (response.IsSuccessStatusCode)
				return response;

			using (response) {
				throw new ClaudeException (response.StatusCode switch {
					HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => Localization.Settings.ScoutClaudeDenied,
					HttpStatusCode.PaymentRequired => Localization.Settings.ScoutClaudeBilling,
					HttpStatusCode.TooManyRequests => Localization.Settings.ScoutClaudeLimit,
					HttpStatusCode.BadRequest or HttpStatusCode.NotFound => Localization.Settings.ScoutClaudeRejected,
					_ => Localization.Settings.ScoutClaudeUnavailable
				});
			}
		}

		static string Required (JsonNode node, string field) =>
			node[field]?.GetValue<string> () is { Length: > 0 } value ? value : throw new JsonException ();

		/// <summary>
		/// Lists model identifiers in catalog order without running inference or sending mail.
		/// </summary>
		internal async Task<string[]> ListModelsAsync (CancellationToken cancellationToken)
		{
			using var stop = CancellationTokenSource.CreateLinkedTokenSource (cancellationToken);
			var models = new List<string> ();
			string path = "models?limit=100";

			lowEffortModels.Clear ();
			stop.CancelAfter (TimeSpan.FromSeconds (60));

			while (true) {
				using var response = await SendAsync (path, null, stop.Token);

				await response.Content.LoadIntoBufferAsync (1024 * 1024, stop.Token);
				var root = JsonNode.Parse (await response.Content.ReadAsByteArrayAsync (stop.Token), documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false });

				if (root?["data"] is not JsonArray data)
					throw new JsonException ();

				foreach (var model in data) {
					var id = Required (model ?? throw new JsonException (), "id");

					models.Add (id);
					if (model["capabilities"]?["effort"]?["low"]?["supported"]?.GetValue<bool> () == true)
						lowEffortModels.Add (id);
				}

				if (root["has_more"]?.GetValue<bool> () != true)
					return models.ToArray ();

				if (data.Count == 0 || models.Count >= 1000)
					throw new JsonException ();

				path = "models?limit=100&after_id=" + Uri.EscapeDataString (Required (root, "last_id"));
			}
		}

		static JsonArray MailTools ()
		{
			var tools = new JsonArray ();

			foreach (var tool in ScoutMailTools.Definitions) {
				tools.Add ((JsonNode) new JsonObject {
					["name"] = tool.Name, ["description"] = tool.Description, ["input_schema"] = JsonNode.Parse (tool.Schema)
				});
			}

			return tools;
		}

		static async Task<(string Reason, JsonArray Content)> ReadMessageAsync (HttpResponseMessage response, ScoutSummaryProgress? progress,
			CancellationToken cancellationToken)
		{
			using var stream = await response.Content.ReadAsStreamAsync (cancellationToken);
			var content = new JsonArray ();
			var buffer = new StringBuilder ();
			JsonObject? block = null;
			string? reason = null;
			bool started = false;

			await foreach (var item in SseParser.Create (stream).EnumerateAsync (cancellationToken)) {
				var data = JsonNode.Parse (item.Data, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }) ?? throw new JsonException ();
				var type = Required (data, "type");

				if (type.StartsWith ("content_block_", StringComparison.Ordinal) &&
					(!started || reason != null || data["index"]?.GetValue<int> () != content.Count))
					throw new JsonException ();

				switch (type) {
				case "message_start":
					if (started || data["message"]?["role"]?.GetValue<string> () != "assistant")
						throw new JsonException ();

					started = true;
					break;
				case "content_block_start":
					if (block != null || data["content_block"] is not JsonObject next)
						throw new JsonException ();

					data.AsObject ().Remove ("content_block");
					block = next;
					buffer.Clear ();

					if (progress != null && Required (block, "type") == "text") {
						if (content.Count > 0)
							progress.Report ("\n");

						progress.Report (block["text"]?.GetValue<string> () ?? "");
					}

					break;
				case "content_block_delta":
					if (block == null || data["delta"] is not JsonObject delta)
						throw new JsonException ();

					switch (Required (block, "type"), Required (delta, "type")) {
					case ("text", "text_delta"):
						var text = delta["text"]?.GetValue<string> () ?? throw new JsonException ();

						buffer.Append (text);
						progress?.Report (text);
						break;
					case ("tool_use", "input_json_delta"):
						buffer.Append (delta["partial_json"]?.GetValue<string> () ?? throw new JsonException ());
						break;
					case ("thinking", "thinking_delta"):
						buffer.Append (delta["thinking"]?.GetValue<string> () ?? throw new JsonException ());
						break;
					case ("thinking", "signature_delta"):
						block["signature"] = Required (delta, "signature");
						break;
					default:
						throw new JsonException ();
					}

					break;
				case "content_block_stop":
					if (block == null)
						throw new JsonException ();

					switch (Required (block, "type")) {
					case "text":
					case "thinking":
						var field = Required (block, "type");

						block[field] = block[field]?.GetValue<string> () + buffer.ToString ();
						break;
					case "tool_use":
						if (buffer.Length > 0)
							block["input"] = JsonNode.Parse (buffer.ToString (), documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false });
						break;
					case "redacted_thinking":
						break;
					default:
						throw new JsonException ();
					}

					content.Add ((JsonNode) block);
					block = null;
					break;
				case "message_delta":
					if (!started || block != null)
						throw new JsonException ();

					reason = data["delta"]?["stop_reason"]?.GetValue<string> () ?? reason;
					break;
				case "message_stop":
					if (block != null || reason is not ("end_turn" or "tool_use"))
						throw new ClaudeException (Localization.Settings.ScoutClaudeIncomplete);

					return (reason, content);
				case "error":
					throw new ClaudeException (Localization.Settings.ScoutClaudeUnavailable);
				}
			}

			throw new ClaudeException (Localization.Settings.ScoutClaudeIncomplete);
		}

		static async Task<JsonNode> CallAsync (ScoutMailTools tools, JsonNode call, CancellationToken cancellationToken)
		{
			var id = Required (call, "id");
			var name = Required (call, "name");
			var args = new Dictionary<string, object?> (StringComparer.Ordinal);

			if (name is not ("search_mail" or "read_mail") || call["input"] is not JsonObject input)
				throw new JsonException ();

			foreach (var field in input)
				args.Add (field.Key, field.Value is JsonValue value ? value.GetValue<JsonElement> () : null);

			var result = await tools.InvokeAsync (name, args, cancellationToken);

			return new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = id, ["content"] = result };
		}

		/// <summary>
		/// Sends a snapshot of the selected chat and returns only a complete assistant answer.
		/// </summary>
		/// <remarks>
		/// Only the initial My mail question may use tools. Each continuation returns the whole assistant
		/// message, including signed thinking blocks, followed by the results of its verified local calls.
		/// </remarks>
		internal async Task<string> CompleteAsync (string model, IReadOnlyList<(string Prompt, string Reply)> history,
			string prompt, ScoutMail? mail, ScoutMailTools? tools, CancellationToken cancellationToken, ScoutSummaryProgress? progress = null)
		{
			if (string.IsNullOrWhiteSpace (model) || (tools != null && (mail != null || history.Count != 0)))
				throw new ClaudeException (Localization.Settings.ScoutClaudeRejected);

			using var stop = CancellationTokenSource.CreateLinkedTokenSource (cancellationToken);
			var messages = OpenAIChatClient.Messages (history, prompt, mail);
			var body = new JsonObject { ["model"] = model, ["messages"] = messages, ["max_tokens"] = 4096, ["stream"] = true };
			int remaining = 7;

			stop.CancelAfter (TimeSpan.FromMinutes (2));

			if (progress?.LowEffort == true)
				body["output_config"] = new JsonObject { ["effort"] = "low" };

			if (mail != null) {
				body["system"] = messages[0]!["content"]!.GetValue<string> ();
				messages.RemoveAt (0);
			} else if (tools != null) {
				body["system"] = ScoutMailTools.Instructions;
				body["tools"] = MailTools ();
			}

			progress?.Timing.Mark ("claude.request");
			while (true) {
				using var response = await SendAsync ("messages", body, stop.Token);

				progress?.Timing.Mark ("claude.headers");
				var (reason, content) = await ReadMessageAsync (response, progress, stop.Token);
				var calls = content.OfType<JsonObject> ().Where (item => Required (item, "type") == "tool_use").ToArray ();

				stop.Token.ThrowIfCancellationRequested ();

				if (reason == "end_turn") {
					var text = content.OfType<JsonObject> ().Where (item => Required (item, "type") == "text").Select (item => Required (item, "text"));
					var answer = string.Join ('\n', text).Trim ();

					return calls.Length == 0 && answer.Length > 0 ? answer : throw new JsonException ();
				}

				if (tools == null || calls.Length == 0 || calls.Length > remaining)
					throw new ClaudeException (Localization.Settings.ScoutClaudeRejected);

				var results = new JsonArray ();

				foreach (var call in calls)
					results.Add (await CallAsync (tools, call, stop.Token));

				messages.Add ((JsonNode) new JsonObject { ["role"] = "assistant", ["content"] = content });
				messages.Add ((JsonNode) new JsonObject { ["role"] = "user", ["content"] = results });
				remaining -= calls.Length;

				if (remaining == 0)
					body["tool_choice"] = new JsonObject { ["type"] = "none" };
			}
		}
	}
}
