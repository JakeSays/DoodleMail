// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;
using DoodleMail.Desktop;
using DoodleMail.Storage;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	/// <summary>
	/// Compares the English parser and a local instruction model on synthetic mail
	/// requests. No account, message, embedding index or user search history is read.
	/// </summary>
	[TestFixture]
	public class SearchIntentBenchmark
	{
		const string Instructions = """
			Convert the user's mail request to one JSON object. The user supplies the action.
			{"action":"search" or "refine","topic":"literal topic in original language or empty string","filters":[]}
			For refine return only new or corrected filters, always with an empty topic. Do not repeat prior filters.
			Use only these filter shapes, one per requested constraint:
			{"kind":"from","value":"sender"} or {"kind":"to","value":"recipient"}
			{"kind":"read","value":false} for unread, true for read
			{"kind":"flagged","value":true} or false for unflagged
			{"kind":"attachments","value":true} or false for no attachments
			{"kind":"within","value":7,"unit":"day"} for a rolling duration; use the requested integer
			{"kind":"calendar","unit":"month","previous":true} for last month; false for this month
			Units are day, week, month, year. Never invent dates, names or filters.
			Example: search: messages to Tom about gardening
			{"action":"search","topic":"gardening","filters":[{"kind":"to","value":"Tom"}]}
			Example: refine: just the past four weeks
			{"action":"refine","topic":"","filters":[{"kind":"within","value":4,"unit":"week"}]}
			""";

		const string StructuredInstructions = """
			Convert the user's mail request to one JSON object. Copy the supplied action (search or refine).
			Keep only the literal topic in the original language, or an empty string if none.
			For refine return only new or corrected filters, always with an empty topic. Do not repeat prior filters.
			Include one filter per requested constraint. All filter fields are strings.
			For from and to use the literal sender or recipient name. For read, flagged and attachments
			use "true" or "false" (unread means read is "false"). Set unit to "none" for these filters.
			For within use a positive count in digits for a rolling duration.
			For calendar use "previous" for last period or "current" for this period.
			For both date filters use day, week, month or year as the unit. Never invent dates, names or filters.
			Example: search: messages to Tom about gardening
			{"action":"search","topic":"gardening","filters":[{"kind":"to","value":"Tom","unit":"none"}]}
			Example: refine: just the past four weeks
			{"action":"refine","topic":"","filters":[{"kind":"within","value":"4","unit":"week"}]}
			""";

		const string StructuredSchema = """
			{
			  "type":"object",
			  "properties":{
			    "action":{"type":"string","enum":["search","refine"]},
			    "topic":{"type":"string"},
			    "filters":{"type":"array","items":{
			      "type":"object",
			      "properties":{
			        "kind":{"type":"string","enum":["from","to","read","flagged","attachments","within","calendar"]},
			        "value":{"type":"string"},
			        "unit":{"type":"string","enum":["none","day","week","month","year"]}
			      },
			      "required":["kind","value","unit"]
			    }}
			  },
			  "required":["action","topic","filters"]
			}
			""";

		sealed record StructuredFilter (string Kind, string Value, string Unit);
		sealed record StructuredIntent (SearchAction Action, string Topic, StructuredFilter[] Filters);

		static readonly DateOnly today = new DateOnly (2026, 12, 26);
		static readonly JsonSerializerOptions json = new JsonSerializerOptions {
			TypeInfoResolver = JsonSerializerOptions.Default.TypeInfoResolver,
			PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
			AllowOutOfOrderMetadataProperties = true,
			AllowDuplicateProperties = false,
			UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
			RespectRequiredConstructorParameters = true,
			RespectNullableAnnotations = true,
			Converters = { new JsonStringEnumConverter (JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
		};

		static readonly (string Language, string[] Requests)[] samples = [
			("en", ["only from the past 2 years", "unread messages with attachments", "from Pat last month about cameras",
				"only ones without attachments", "actually, make that three years", "to Alex about trains"]),
			("fr", ["seulement les deux dernières années", "messages non lus avec pièces jointes", "de Pat le mois dernier à propos des appareils photo",
				"uniquement ceux sans pièces jointes", "en fait, plutôt trois ans", "à Alex au sujet des trains"]),
			("es", ["solo de los últimos dos años", "mensajes no leídos con archivos adjuntos", "de Pat el mes pasado sobre cámaras",
				"solo los que no tienen archivos adjuntos", "mejor que sean tres años", "para Alex sobre trenes"]),
			("de", ["nur aus den letzten zwei Jahren", "ungelesene Nachrichten mit Anhängen", "von Pat letzten Monat über Kameras",
				"nur die ohne Anhänge", "eigentlich doch drei Jahre", "an Alex über Züge"])
		];

		static IEnumerable<(string Text, SearchIntent Expected, SearchIntent? Prior)> Cases (string language, string[] requests)
		{
			var cameras = language switch { "fr" => "appareils photo", "es" => "cámaras", "de" => "Kameras", _ => "cameras" };
			var trains = language switch { "es" => "trenes", "de" => "Züge", _ => "trains" };
			var rolling = new SearchIntent (SearchAction.Refine, "", [new SearchIntent.Within (2, SearchUnit.Year)]);

			yield return (requests[0], rolling, null);
			yield return (requests[1], new SearchIntent (SearchAction.Search, "", [new SearchIntent.Read (false), new SearchIntent.Attachments (true)]), null);
			yield return (requests[2], new SearchIntent (SearchAction.Search, cameras,
				[new SearchIntent.From ("Pat"), new SearchIntent.Calendar (SearchUnit.Month, true)]), null);
			yield return (requests[3], new SearchIntent (SearchAction.Refine, "", [new SearchIntent.Attachments (false)]), null);
			yield return (requests[4], new SearchIntent (SearchAction.Refine, "", [new SearchIntent.Within (3, SearchUnit.Year)]), rolling);
			yield return (requests[5], new SearchIntent (SearchAction.Search, trains, [new SearchIntent.To ("Alex")]), null);
		}

		static SearchIntent Interpret (string text, SearchAction action)
		{
			if (action == SearchAction.Search)
				return NaturalSearch.Parse (text, today).Intent;

			var search = NaturalSearch.Parse ("cameras", today).WithFollowUps ([text], SearchSyntax.Gmail);

			return new SearchIntent (action, "", search.FollowUps.Select (filter => filter.Condition).ToArray ());
		}

		static SearchIntent Decode (string content)
		{
			var intent = JsonSerializer.Deserialize<SearchIntent> (content, json) ?? throw new JsonException ("Missing intent.");

			intent.Format (SearchSyntax.Gmail, today);
			return intent;
		}

		static SearchIntent.Condition DecodeFilter (StructuredFilter filter)
		{
			return filter switch {
				("from", var name, "none") => new SearchIntent.From (name),
				("to", var name, "none") => new SearchIntent.To (name),
				("read", "true" or "false", "none") => new SearchIntent.Read (filter.Value == "true"),
				("flagged", "true" or "false", "none") => new SearchIntent.Flagged (filter.Value == "true"),
				("attachments", "true" or "false", "none") => new SearchIntent.Attachments (filter.Value == "true"),
				("within", var value, var unit) when int.TryParse (value, NumberStyles.None, CultureInfo.InvariantCulture, out int count) =>
					new SearchIntent.Within (count, DecodeUnit (unit)),
				("calendar", "current" or "previous", var unit) => new SearchIntent.Calendar (DecodeUnit (unit), filter.Value == "previous"),
				_ => throw new FormatException ("Invalid structured filter.")
			};
		}

		static SearchUnit DecodeUnit (string unit)
		{
			return unit switch {
				"day" => SearchUnit.Day,
				"week" => SearchUnit.Week,
				"month" => SearchUnit.Month,
				"year" => SearchUnit.Year,
				_ => throw new FormatException ("Invalid date unit.")
			};
		}

		static SearchIntent DecodeStructured (string content)
		{
			var result = JsonSerializer.Deserialize<StructuredIntent> (content, json) ?? throw new JsonException ("Missing intent.");
			var intent = new SearchIntent (result.Action, result.Topic, result.Filters.Select (DecodeFilter).ToArray ());

			intent.Format (SearchSyntax.Gmail, today);
			return intent;
		}

		static JsonNode IntentSchema ()
		{
			// llama.cpp generates fields in schema order. Choose the discriminator
			// before its value so e.g. a recipient is not mistaken for a sender.
			return json.GetJsonSchemaAsNode (typeof (SearchIntent), new JsonSchemaExporterOptions {
				TransformSchemaNode = (_, node) => {
					if (node is JsonObject obj && obj["properties"] is JsonObject properties && properties.Remove ("kind", out var kind)) {
						properties.Insert (0, "kind", kind);
						obj["required"] = new JsonArray (properties.Select (pair => (JsonNode) pair.Key).ToArray ());
					}

					return node;
				}
			});
		}

		static bool Matches (SearchIntent actual, SearchIntent expected)
		{
			return actual.Action == expected.Action && actual.Topic == expected.Topic &&
				actual.Filters.Count == expected.Filters.Count && actual.Filters.ToHashSet ().SetEquals (expected.Filters);
		}

		/// <summary>
		/// Verify that a model response compiles through the same calendar and quoting
		/// rules as the English parser, without accepting arbitrary search expressions.
		/// </summary>
		[Test]
		public void ModelIntentUsesTheSameLocalFilters ()
		{
			var intent = Decode ("""
				{"action":"refine","topic":"","filters":[{"kind":"within","value":2,"unit":"year"},{"kind":"attachments","value":false}]}
				""");
			var fallback = Interpret ("only from the past 2 years without attachments", SearchAction.Refine);

			Assert.That (Matches (intent, fallback), Is.True);
			Assert.That (intent.Format (SearchSyntax.Outlook, today), Is.EqualTo ("received:2024-12-26..2026-12-26 hasattachment:no"));
			Assert.Throws<JsonException> (() => Decode ("""{"action":"search","topic":"","filters":[{"kind":"raw","value":"is:read"}]}"""));
			Assert.Throws<JsonException> (() => Decode ("""{"action":"refine","topic":"","filters":[{"kind":"read"}]}"""));
			Assert.Throws<FormatException> (() => Decode ("""{"action":"refine","topic":"","filters":[{"kind":"within","value":0,"unit":"day"}]}"""));
		}

		/// <summary>
		/// Verifies that the uniform Windows filter shape still enforces the typed search rules.
		/// </summary>
		[Test]
		public void StructuredFiltersRequireCompatibleValuesAndUnits ()
		{
			var intent = DecodeStructured ("""
				{"action":"search","topic":"cameras","filters":[{"kind":"from","value":"Pat","unit":"none"},
				{"kind":"calendar","value":"previous","unit":"month"},{"kind":"read","value":"false","unit":"none"}]}
				""");

			Assert.That (intent.Filters, Is.EqualTo (new SearchIntent.Condition[] {
				new SearchIntent.From ("Pat"), new SearchIntent.Calendar (SearchUnit.Month, true), new SearchIntent.Read (false)
			}));
			Assert.Throws<FormatException> (() => DecodeStructured ("""{"action":"search","topic":"","filters":[{"kind":"from","value":"Pat","unit":"year"}]}"""));
			Assert.Throws<FormatException> (() => DecodeStructured ("""{"action":"refine","topic":"","filters":[{"kind":"read","value":"no","unit":"none"}]}"""));
			Assert.Throws<FormatException> (() => DecodeStructured ("""{"action":"refine","topic":"","filters":[{"kind":"within","value":"0","unit":"week"}]}"""));
			Assert.Throws<JsonException> (() => DecodeStructured ("""{"action":"refine","topic":"","filters":[{"kind":"read","value":"true","unit":"none","raw":"is:read"}]}"""));
		}

		/// <summary>
		/// Measures exact intent matches, invalid responses and elapsed request time
		/// against one locally loaded model. Includes the first request in the timings.
		/// Constrain generation to the same schema used to validate the returned intent.
		/// </summary>
		[Test, Explicit ("Requires a local llama-server on 127.0.0.1:18451 with a single instruction model.")]
		public async Task CompareLocalInterpreter ()
		{
			using var client = new HttpClient (new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
			var schema = IntentSchema ();

			await CompareInterpreter (Decode, async input => {
				var request = new {
					messages = new[] { new { role = "system", content = Instructions }, new { role = "user", content = input } },
					temperature = 0, seed = 42, max_tokens = 160,
					response_format = new { type = "json_schema", json_schema = new { name = "mail_search", strict = true, schema } }
				};
				using var response = await client.PostAsJsonAsync ("http://127.0.0.1:18451/v1/chat/completions", request);

				response.EnsureSuccessStatusCode ();
				var result = await response.Content.ReadFromJsonAsync<JsonElement> ();

				return result.GetProperty ("choices")[0].GetProperty ("message").GetProperty ("content").GetString ();
			});
		}

		/// <summary>
		/// Runs the synthetic requests through a registered Windows AI probe. The
		/// model is loaded once, but each request starts with a fresh context.
		/// </summary>
		[Test, Explicit ("Requires a signed, registered Windows AI probe and a ready local language model.")]
		public Task CompareWindowsInterpreter ()
		{
			return RunWindowsInterpreter (Instructions, null, Decode);
		}

		/// <summary>
		/// Constrains Windows AI generation to a uniform filter schema and scores the
		/// locally validated conditions against the same synthetic requests.
		/// </summary>
		[Test, Explicit ("Requires a signed, registered Windows AI probe and a ready local language model.")]
		public Task CompareWindowsStructuredInterpreter ()
		{
			return RunWindowsInterpreter (StructuredInstructions, StructuredSchema, DecodeStructured);
		}

		static async Task RunWindowsInterpreter (string instructions, string? schema, Func<string, SearchIntent> decode)
		{
			var path = Environment.GetEnvironmentVariable ("DOODLEMAIL_WINDOWS_AI_PROBE");

			if (string.IsNullOrEmpty (path) || !Path.IsPathFullyQualified (path))
				throw new InvalidOperationException ("Set DOODLEMAIL_WINDOWS_AI_PROBE to the full path of the registered probe.");

			var info = new ProcessStartInfo (path, "--search-intent") {
				UseShellExecute = false,
				RedirectStandardInput = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true
			};
			using var probe = Process.Start (info) ?? throw new InvalidOperationException ("Could not start Windows AI probe.");
			var diagnostics = probe.StandardError.ReadToEndAsync ();
			using var timeout = new CancellationTokenSource (TimeSpan.FromMinutes (5));

			try {
				var model = await probe.StandardOutput.ReadLineAsync (timeout.Token);

				if (model == null)
					throw new EndOfStreamException ("Windows AI probe exited before loading the model.");

				TestContext.Progress.WriteLine (model);
				await probe.StandardInput.WriteLineAsync (JsonSerializer.Serialize (new { instructions, schema }));
				await CompareInterpreter (decode, async input => {
					await probe.StandardInput.WriteLineAsync (JsonSerializer.Serialize (input));
					var line = await probe.StandardOutput.ReadLineAsync (timeout.Token);

					return JsonSerializer.Deserialize<string> (line ?? throw new EndOfStreamException ("Windows AI probe exited early."));
				});

				probe.StandardInput.Close ();
				await probe.WaitForExitAsync (timeout.Token);
				Assert.That (probe.ExitCode, Is.Zero);
			} finally {
				if (!probe.HasExited)
					probe.Kill ();

				TestContext.Progress.Write (await diagnostics);
			}
		}

		static async Task CompareInterpreter (Func<string, SearchIntent> decode, Func<string, Task<string?>> generate)
		{
			var times = new List<double> ();
			int total = 0, baseline = 0, correct = 0, invalid = 0;
			int refinements = 0, refined = 0, missingFilters = 0;

			foreach (var (language, requests) in samples) {
				int hits = 0, parsed = 0;

				foreach (var (text, expected, prior) in Cases (language, requests)) {
					var context = prior == null ? "" : "Previous: " + JsonSerializer.Serialize (prior, json) + "\n";
					var input = context + expected.Action.ToString ().ToLowerInvariant () + ": " + text;
					var watch = Stopwatch.StartNew ();
					var content = await generate (input);

					times.Add (watch.Elapsed.TotalMilliseconds);
					if (expected.Action == SearchAction.Refine)
						refinements++;

					try {
						if (Matches (Interpret (text, expected.Action), expected))
							parsed++;
					} catch (FormatException) {
						// The English parser explicitly rejects unsupported follow-ups.
					}

					try {
						var actual = decode (content ?? throw new JsonException ("No content."));

						if (Matches (actual, expected)) {
							hits++;
							if (expected.Action == SearchAction.Refine)
								refined++;
						} else {
							if (expected.Filters.Except (actual.Filters).Any ())
								missingFilters++;

							TestContext.Progress.WriteLine ($"Mismatch ({language}): {text} => {content}");
						}
					} catch (Exception ex) when (ex is FormatException or JsonException or NotSupportedException) {
						invalid++;
						TestContext.Progress.WriteLine ($"Invalid ({language}): {text} => {ex.Message}");
					}
				}

				TestContext.Progress.WriteLine ($"{language}: parser {parsed}/{requests.Length}, model {hits}/{requests.Length}");
				total += requests.Length;
				baseline += parsed;
				correct += hits;
			}

			times.Sort ();
			TestContext.Progress.WriteLine ($"Total: parser {baseline}/{total}, model {correct}/{total}, invalid {invalid}, " +
				$"valid but missing an expected filter {missingFilters}, refinements {refined}/{refinements}, " +
				$"median {(times[(total - 1) / 2] + times[total / 2]) / 2:F0} ms, max {times[^1]:F0} ms");
		}
	}
}
