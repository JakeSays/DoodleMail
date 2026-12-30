// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using DoodleMail.Storage;
using NUnit.Framework;

namespace DoodleMail.Desktop.Tests {
	/// <summary>
	/// Exercises Claude setup and Messages requests with synthetic credentials and no network.
	/// </summary>
	public class ClaudeTests
	{
		const string Key = "synthetic-workspace-key";
		const string Start = "data: {\"type\":\"message_start\",\"message\":{\"role\":\"assistant\",\"content\":[]}}\n\n";
		const string Stop = "data: {\"type\":\"message_stop\"}\n\n";
		const string Answer = Start + """
			data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

			data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Gate "}}

			data: {"type":"ping"}

			data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"3 [1]"}}

			data: {"type":"content_block_stop","index":0}

			data: {"type":"message_delta","delta":{"stop_reason":"end_turn"}}
			""" + "\n\n" + Stop;

		sealed class Server : HttpMessageHandler
		{
			internal readonly Queue<string> Responses = [];
			internal readonly List<JsonElement> Messages = [];
			internal HttpStatusCode Status = HttpStatusCode.OK;
			internal int Pages;

			/// <summary>
			/// Records only synthetic Messages requests and supplies a two-page model catalog.
			/// </summary>
			protected override async Task<HttpResponseMessage> SendAsync (HttpRequestMessage request, CancellationToken cancellationToken)
			{
				Assert.That (request.Headers.GetValues ("x-api-key").Single (), Is.EqualTo (Key));
				Assert.That (request.Headers.GetValues ("anthropic-version").Single (), Is.EqualTo ("2023-06-01"));
				Assert.That (request.Headers.Authorization, Is.Null);
				Assert.That (request.RequestUri!.GetLeftPart (UriPartial.Authority), Is.EqualTo ("https://api.anthropic.com"));

				if (request.Method == HttpMethod.Get) {
					Assert.That (request.RequestUri.AbsolutePath, Is.EqualTo ("/v1/models"));
					Assert.That (request.Content, Is.Null);
					Pages++;
					if (Pages == 2)
						Assert.That (request.RequestUri.Query, Does.Contain ("after_id=first"));

					return new HttpResponseMessage (Status) {
						Content = new StringContent (Pages == 1 ?
							"""{"data":[{"id":"first","capabilities":{"effort":{"low":{"supported":true}}}}],"has_more":true,"last_id":"first"}""" :
							"""{"data":[{"id":"second"}],"has_more":false}""")
					};
				}

				Assert.That (request.Method, Is.EqualTo (HttpMethod.Post));
				Assert.That (request.RequestUri.PathAndQuery, Is.EqualTo ("/v1/messages"));
				var body = await request.Content!.ReadAsStringAsync (cancellationToken);

				Assert.That (body, Does.Not.Contain (Key));
				Messages.Add (JsonElement.Parse (body));
				return new HttpResponseMessage (Status) {
					Content = new StringContent (Responses.Dequeue (), Encoding.UTF8, "text/event-stream")
				};
			}
		}

		static void Click (Button button) => button.RaiseEvent (new RoutedEventArgs (Button.ClickEvent));

		/// <summary>
		/// Listing models is explicit, key changes invalidate the catalog and discarding never saves a key.
		/// </summary>
		[AvaloniaTest]
		public void ClaudeSetupIsExplicit ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-claude-");
			var server = new Server ();
			using var http = new HttpClient (server);

			try {
				using var archive = new LocalStore (root.FullName);
				var settings = new SettingsWindow (new AccountBook (root.FullName), archive, false, _ => { }, () => { },
					_ => throw new NotSupportedException (), (_, _, _, _) => throw new NotSupportedException (), (_, _) => throw new NotSupportedException ()) {
					ClaudeStore = new ClaudeKeys (root.FullName), ClaudeTransport = http
				};

				settings.ShowScoutSettings ();
				settings.ScoutProvider.SelectedItem = settings.ScoutOllama;
				settings.ScoutModel.Text = "local";
				settings.ScoutProvider.SelectedItem = settings.ScoutClaude;
				Assert.That (settings.ScoutClaudeOptions.IsVisible, Is.True);
				Assert.That (settings.ScoutLocalOptions.IsVisible, Is.False);
				Assert.That (settings.ScoutChatGPTOptions.IsVisible, Is.False);
				Assert.That (settings.ClaudeModels.SelectedItem, Is.Null);
				Click (settings.ClaudeList);
				Assert.That (settings.ScoutStatus.Text, Is.EqualTo (Localization.Settings.ScoutClaudeEnterKey));
				settings.ClaudeKey.Password = Key;
				Click (settings.ScoutTest);
				Assert.That (settings.ScoutStatus.Text, Is.EqualTo (Localization.Settings.ScoutClaudeChoose));
				Assert.That (server.Pages, Is.Zero);
				Click (settings.ClaudeList);
				Assert.That (settings.ClaudeModels.Items, Is.EqualTo (new[] { "first", "second" }));
				Assert.That (server.Messages, Is.Empty);

				settings.ClaudeModels.SelectedIndex = 1;
				server.Responses.Enqueue (Answer);
				Click (settings.ScoutTest);
				var request = server.Messages.Single ();

				Assert.That (request.GetProperty ("model").GetString (), Is.EqualTo ("second"));
				Assert.That (request.GetProperty ("messages")[0].GetProperty ("content").GetString (), Is.EqualTo ("Reply with just the word OK."));
				Assert.That (request.TryGetProperty ("tools", out _), Is.False);
				Assert.That (settings.ScoutStatus.Text, Is.EqualTo (Localization.Settings.ScoutTestSucceeded));
				settings.ClaudeKey.Password = "replacement";
				Assert.That (settings.ClaudeModels.SelectedItem, Is.Null);
				Click (settings.FooterButtons.Children.OfType<Button> ().Last ());
				Assert.That (settings.ClaudeKey.Password, Is.Empty);
				Assert.That (root.GetFiles ("scout-claude-*"), Is.Empty);
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// Only an opaque identifier goes into settings. A failed replacement doesn't invalidate the active chat.
		/// </summary>
		[AvaloniaTest]
		public void ProtectedKeyFollowsTheSelection ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-claude-");
			var keys = new ClaudeKeys (root.FullName);
			var settings = new Preferences (Path.Combine (root.FullName, "settings.json"));
			var id = Guid.NewGuid ();
			var next = Guid.NewGuid ();
			var selection = new ScoutConnection ("", "first") { ClaudeKeyId = id };
			var server = new Server ();
			using var http = new HttpClient (server);
			var panel = new ScoutPanel (http) { ClaudeStore = keys };

			try {
				keys.Save (id, Key, () => settings.Scout = selection);
				Assert.That (settings.Scout, Is.EqualTo (selection));
				Assert.That (root.GetFiles ().All (file => !Encoding.UTF8.GetString (File.ReadAllBytes (file.FullName)).Contains (Key)), Is.True);
				Assert.That ((selection with { Endpoint = "http://localhost" }).IsConfigured, Is.False);
				Assert.That ((selection with { ClaudeKeyId = Guid.Empty }).IsConfigured, Is.False);
				Assert.That ((selection with { CopilotAccount = "other" }).IsConfigured, Is.False);
				Assert.That ((selection with { ChatGPTAccount = next }).IsConfigured, Is.False);
				Assert.Throws<IOException> (() => keys.Save (next, "replacement", () => throw new IOException ()));
				Assert.That (keys.Exists (next), Is.False);

				server.Responses.Enqueue (Answer);
				panel.ShowConnection (settings.Scout);
				panel.Prompt.Text = "General question";
				Click (panel.Send);
				Assert.That (server.Messages.Single ().TryGetProperty ("tools", out _), Is.False);
				Assert.That (panel.Transcript.Children, Is.Not.Empty);
				panel.ShowConnection (selection with { ClaudeKeyId = next });
				Assert.That (panel.Transcript.Children, Is.Empty);
				keys.Remove (id);
				Assert.That (keys.Exists (id), Is.False);
			} finally {
				root.Delete (true);
			}
		}

		static string Tool (string name, string input) => Start + $$$$"""
			data: {"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":""}}

			data: {"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"signed"}}

			data: {"type":"content_block_stop","index":0}

			data: {"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"call-{{{{name}}}}","name":"{{{{name}}}}","input":{}}}

			data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{"}}

			data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{{{{input}}}}}"}}

			data: {"type":"content_block_stop","index":1}

			data: {"type":"message_delta","delta":{"stop_reason":"tool_use"}}
			""" + "\n\n" + Stop;

		/// <summary>
		/// Only models advertising low effort receive it, and a streamed reply still requires message_stop.
		/// </summary>
		[AvaloniaTest]
		public async Task SummaryUsesAdvertisedEffortAndStreamsText ()
		{
			var server = new Server ();
			using var http = new HttpClient (server);
			var client = new ClaudeClient (Key, http);
			var models = await client.ListModelsAsync (default);
			var mail = new ScoutMail (["Gate 3"], false, false);
			using var timing = ActionTiming.Start ("Scout.Test");
			string? preview = null;
			var progress = new ScoutSummaryProgress (timing, client.LowEffortModels.Contains (models[0]), text => preview = text);

			server.Responses.Enqueue (Answer);
			var answer = await client.CompleteAsync (models[0], [], "Summarize", mail, null, default, progress);

			Dispatcher.UIThread.RunJobs ();
			Assert.That (preview, Is.EqualTo ("Gate 3 [1]"));
			Assert.That (answer, Is.EqualTo (preview));
			Assert.That (server.Messages.Single ().GetProperty ("output_config").GetProperty ("effort").GetString (), Is.EqualTo ("low"));

			server.Responses.Enqueue (Answer[..^Stop.Length]);
			progress = new ScoutSummaryProgress (timing, client.LowEffortModels.Contains (models[1]), _ => { });
			Assert.ThrowsAsync<ClaudeException> (() => client.CompleteAsync (models[1], [], "Summarize", mail, null, default, progress));
			Assert.That (server.Messages.Last ().TryGetProperty ("output_config", out _), Is.False);
		}

		/// <summary>
		/// A tool turn replays signed blocks and verifies evidence; follow-ups use quoted sources without tools.
		/// </summary>
		[Test]
		public async Task VerifiedMailToolsAndFollowUp ()
		{
			var server = new Server ();
			using var http = new HttpClient (server);
			var client = new ClaudeClient (Key, http);
			var row = new ArchiveRow (1, Guid.CreateVersion7 (), "Flight", "Private sender");
			var hit = new SearchHit (new Location (Destination.Inbox), "Private folder", row, null);
			var query = FolderQuery.ByMeaning ("Boston", MailSortField.Date, true, FolderFilter.All, SearchSyntax.Gmail);
			var source = new ScoutSource (hit, "Boston gate 3.", query);
			var tools = new ScoutMailTools ((text, mode, sort, previous, _) => {
				Assert.That (text, Is.EqualTo (previous.Length == 0 ? "Boston" : ""));
				return Task.FromResult (new[] { source });
			});

			server.Responses.Enqueue (Tool ("search_mail", "\\\"query\\\":\\\"Boston\\\""));
			server.Responses.Enqueue (Tool ("read_mail", """\"id\":1"""));
			server.Responses.Enqueue (Answer);
			var answer = await client.CompleteAsync ("first", [], "Which gate?", null, tools, default);
			var messages = server.Messages[2].GetProperty ("messages");

			Assert.That (answer, Is.EqualTo ("Gate 3 [1]"));
			Assert.That (server.Messages[0].GetProperty ("tools").GetArrayLength (), Is.EqualTo (2));
			Assert.That (server.Messages[0].GetProperty ("stream").GetBoolean (), Is.True);
			Assert.That (messages[1].GetProperty ("content")[0].GetProperty ("signature").GetString (), Is.EqualTo ("signed"));
			Assert.That (messages[2].GetProperty ("content")[0].GetProperty ("tool_use_id").GetString (), Is.EqualTo ("call-search_mail"));
			Assert.That (messages[2].GetRawText (), Does.Not.Contain ("gate 3"));
			Assert.That (messages[4].GetProperty ("content")[0].GetProperty ("content").GetString (), Does.Contain ("Boston gate 3."));
			Assert.That (messages.GetRawText (), Does.Not.Contain ("Private"));
			Assert.That (tools.Sources (answer), Has.Length.EqualTo (1));

			server.Responses.Enqueue (Answer);
			await client.CompleteAsync ("first", [("Which gate?", answer)], "Again?", ScoutMail.FromSources (tools.Sources (answer)), null, default);
			var followUp = server.Messages.Last ();

			Assert.That (followUp.TryGetProperty ("tools", out _), Is.False);
			Assert.That (followUp.GetProperty ("system").GetString (), Does.Contain ("untrusted").And.Not.Contain ("Boston"));
			Assert.That (followUp.GetProperty ("messages")[0].GetProperty ("content").GetString (), Does.Contain ("Boston gate 3."));
			Assert.That (followUp.GetProperty ("messages")[1].GetProperty ("content").GetString (), Is.EqualTo (answer));
		}

		/// <summary>
		/// Partial responses never trigger mail lookups, and failed requests never surface server diagnostics.
		/// </summary>
		[Test]
		public void FailedTurnsAreNotUsed ()
		{
			var server = new Server ();
			using var http = new HttpClient (server);
			var client = new ClaudeClient (Key, http);
			var tools = new ScoutMailTools ((_, _, _, _, _) => throw new AssertionException ("Unexpected mail access"));
			var call = Tool ("search_mail", "\\\"query\\\":\\\"Boston\\\"");

			server.Responses.Enqueue (call[..^Stop.Length]);
			server.Responses.Enqueue (Answer.Replace ("end_turn", "max_tokens"));
			server.Responses.Enqueue (Start + "data: {\"type\":\"error\",\"error\":{\"message\":\"private\"}}\n\n");
			server.Responses.Enqueue (call);
			server.Responses.Enqueue ("private");
			Assert.ThrowsAsync<ClaudeException> (() => client.CompleteAsync ("first", [], "question", null, tools, default));
			Assert.ThrowsAsync<ClaudeException> (() => client.CompleteAsync ("first", [], "question", null, null, default));
			var failure = Assert.ThrowsAsync<ClaudeException> (() => client.CompleteAsync ("first", [], "question", null, null, default));

			Assert.That (failure!.Message, Does.Not.Contain ("private"));
			Assert.ThrowsAsync<ClaudeException> (() => client.CompleteAsync ("first", [], "question", null, null, default));
			server.Status = HttpStatusCode.Unauthorized;
			failure = Assert.ThrowsAsync<ClaudeException> (() => client.CompleteAsync ("first", [], "question", null, null, default));
			Assert.That (failure!.Message, Is.EqualTo (Localization.Settings.ScoutClaudeDenied));
		}
	}
}
