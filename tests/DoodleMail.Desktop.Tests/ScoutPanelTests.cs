// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DoodleMail.Storage;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using Microsoft.Data.Sqlite;
#if SCOUT_COPILOT_PROVIDER
using Microsoft.Extensions.AI;
#endif
using MimeKit;
using NUnit.Framework;

namespace DoodleMail.Desktop.Tests {
	public class ScoutPanelTests
	{
		sealed class ChatServer : HttpMessageHandler
		{
			internal readonly List<(string Role, string Content)[]> Requests = [];
			internal TaskCompletionSource<HttpResponseMessage>? Pending;
			internal HttpStatusCode Status = HttpStatusCode.OK;

			protected override async Task<HttpResponseMessage> SendAsync (HttpRequestMessage request, CancellationToken cancellationToken)
			{
				using var body = JsonDocument.Parse (await request.Content!.ReadAsStringAsync (cancellationToken));
				var messages = body.RootElement.GetProperty ("messages").EnumerateArray ();

				Requests.Add (messages.Select (message => (message.GetProperty ("role").GetString ()!,
					message.GetProperty ("content").GetString ()!)).ToArray ());

				if (Pending != null)
					return await Pending.Task.WaitAsync (cancellationToken);

				return new HttpResponseMessage (Status) {
					Content = new StringContent ("""{"choices":[{"message":{"role":"assistant","content":"An answer"}}]}""")
				};
			}
		}

		static void Click (Button button) => button.RaiseEvent (new RoutedEventArgs (Button.ClickEvent));

		static void SelectScope (ScoutPanel panel, SearchScope scope)
		{
			var menu = (MenuFlyout) panel.ScopePicker.Flyout!;
			var item = menu.Items.OfType<MenuItem> ().Single (item => Equals (item.CommandParameter, scope));

			item.RaiseEvent (new RoutedEventArgs (MenuItem.ClickEvent));
		}

		static MessageContent ReadMessage (MimeEntity body)
		{
			using var stream = MessageStream (body);

			return MessageContent.Read (stream, default);
		}

		static Stream MessageStream (MimeEntity body)
		{
			using var message = new MimeMessage { Subject = "Private subject", Body = body };
			var stream = new MemoryStream ();

			message.From.Add (new MailboxAddress ("Sender", "private@example.org"));
			message.WriteTo (stream);
			stream.Position = 0;

			return stream;
		}

		static ArchiveRow Member (int day)
		{
			return new ArchiveRow (day, Guid.CreateVersion7 (DateTimeOffset.UnixEpoch.AddDays (day)), "Private subject", "Private sender");
		}

		/// <summary>
		/// Changing providers resets the model and a remote URL cannot be used or saved.
		/// </summary>
		[AvaloniaTest]
		public void ProviderPresetsAndValidation ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-scout-");

			try {
				using var archive = new LocalStore (root.FullName);
				var book = new AccountBook (root.FullName);
				var settings = new SettingsWindow (book, archive, false, _ => { }, () => { }, _ => throw new NotSupportedException (),
					(_, _, _, _) => throw new NotSupportedException (), (_, _) => throw new NotSupportedException ());
				var original = settings.ScoutProvider.SelectedItem;

				settings.ShowScoutSettings ();
				Assert.That (settings.AiTab.IsSelected, Is.True);
				Assert.That (settings.ScoutNav.IsChecked, Is.True);
				settings.ScoutProvider.SelectedItem = settings.ScoutOff;
				Assert.That (settings.ScoutOptions.IsVisible, Is.False);
				settings.ScoutProvider.SelectedItem = settings.ScoutOllama;
				Assert.That (settings.ScoutEndpoint.Text, Is.EqualTo ("http://127.0.0.1:11434/v1"));
				settings.ScoutModel.Text = "tiny";
				settings.ScoutProvider.SelectedItem = settings.ScoutLMStudio;
				Assert.That (settings.ScoutEndpoint.Text, Is.EqualTo ("http://127.0.0.1:1234/v1"));
				Assert.That (settings.ScoutModel.Text, Is.Null.Or.Empty);
				Click (settings.ScoutTest);
				Assert.That (settings.ScoutStatus.Text, Is.EqualTo (Localization.Settings.ScoutEnterModel));

				settings.ScoutProvider.SelectedItem = settings.ScoutCustom;
				settings.ScoutEndpoint.Text = "https://example.org/v1";
				settings.ScoutModel.Text = "tiny";
				Click (settings.ScoutListModels);
				Assert.That (settings.ScoutStatus.Text, Is.EqualTo (Localization.Settings.ScoutInvalidEndpoint));
				Assert.That (settings.PreferenceFooter.IsVisible, Is.True);
				Click (settings.FooterButtons.Children.OfType<Button> ().Last ());
				Assert.That (settings.ScoutProvider.SelectedItem, Is.SameAs (original));
				Assert.That (settings.PreferenceFooter.IsVisible, Is.False);
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// The selected provider retains its label and icon when the list is closed.
		/// </summary>
		[AvaloniaTest]
		public void ScoutProviderLabelsAndIcons ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-scout-");

			try {
				using var archive = new LocalStore (root.FullName);
				var settings = new SettingsWindow (new AccountBook (root.FullName), archive, false, _ => { }, () => { },
					_ => throw new NotSupportedException (), (_, _, _, _) => throw new NotSupportedException (), (_, _) => throw new NotSupportedException ());
				var picker = settings.ScoutProvider;

				try {
					settings.Show ();
					settings.ShowScoutSettings ();
					foreach (var option in picker.Items.Cast<SettingsWindow.ScoutProviderRow> ()) {
						picker.SelectedItem = option;
						settings.UpdateLayout ();
						var children = picker.GetVisualDescendants ().ToArray ();

						Assert.That (children.OfType<TextBlock> ().Any (text => text.Text == option.Name && text.IsEffectivelyVisible), Is.True, option.Name);
						if (option == settings.ScoutOff || option == settings.ScoutCustom)
							Assert.That (children.OfType<PathIcon> ().Any (icon => icon.Data != null && icon.IsEffectivelyVisible), Is.True, option.Name);
						else
							Assert.That (children.OfType<Image> ().Any (image => image.Source != null && image.IsEffectivelyVisible), Is.True, option.Name);
					}
				} finally {
					if (settings.PreferenceFooter.IsVisible)
						Click (settings.FooterButtons.Children.OfType<Button> ().Last ());
					settings.Close ();
				}
			} finally {
				root.Delete (true);
			}
		}

#if SCOUT_COPILOT_PROVIDER
		/// <summary>
		/// Copilot never connects implicitly, requires a listed model, and does not reuse a local endpoint.
		/// </summary>
		[AvaloniaTest]
		public void CopilotSetupIsExplicit ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-scout-");

			try {
				using var archive = new LocalStore (root.FullName);
				var book = new AccountBook (root.FullName);
				var settings = new SettingsWindow (book, archive, false, _ => { }, () => { }, _ => throw new NotSupportedException (),
					(_, _, _, _) => throw new NotSupportedException (), (_, _) => throw new NotSupportedException ());
				int connections = 0;

				settings.ConnectCopilotAsync = _ => {
					connections++;
					return Task.FromResult (new ScoutCopilotProfile ("test@github.com", ["alpha", "beta"]));
				};
				settings.ShowScoutSettings ();
				Assert.That (settings.ScoutProvider.Items[0], Is.SameAs (settings.ScoutCopilot));
				settings.ScoutProvider.SelectedItem = settings.ScoutOllama;
				settings.ScoutModel.Text = "local";
				Assert.That (settings.ScoutCopilotOptions.IsVisible, Is.False);
				settings.ScoutProvider.SelectedItem = settings.ScoutCopilot;
				Assert.That (settings.ScoutLocalOptions.IsVisible, Is.False);
				Assert.That (settings.ScoutCopilotOptions.IsVisible, Is.True);
				Assert.That (settings.ScoutEndpoint.Text, Is.Null.Or.Empty);
				Click (settings.ScoutTest);
				Assert.That (settings.ScoutStatus.Text, Is.EqualTo (Localization.Settings.ScoutCopilotConnect));
				Assert.That (connections, Is.Zero);
				Click (settings.ScoutConnect);
				Assert.That (connections, Is.EqualTo (1));
				Assert.That (settings.ScoutAccount.Text, Is.EqualTo (string.Format (Localization.Settings.ScoutCopilotAccount, "test@github.com")));
				Assert.That (settings.ScoutCopilotModel.Items, Is.EqualTo (new[] { "alpha", "beta" }));
				Click (settings.ScoutTest);
				Assert.That (settings.ScoutStatus.Text, Is.EqualTo (Localization.Settings.ScoutCopilotChoose));
				settings.ScoutCopilotModel.SelectedIndex = 1;
				Click (settings.ScoutDisconnect);
				Assert.That (settings.ScoutProvider.SelectedItem, Is.SameAs (settings.ScoutOff));
				Assert.That (settings.ScoutCopilotModel.SelectedItem, Is.Null);
				Assert.That (settings.ScoutCopilotOptions.IsVisible, Is.False);
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// Older saved local models never opt into Copilot. A changed identity or missing model prevents any send.
		/// </summary>
		[Test]
		public void CopilotRequiresTheSavedAccountAndModel ()
		{
			var local = JsonSerializer.Deserialize ("""{"endpoint":"http://localhost:1234/v1","model":"alpha"}""", PreferencesJson.Default.ScoutConnection)!;
			var profile = new ScoutCopilotProfile ("test@github.com", ["alpha"]);
			var selection = new ScoutConnection (string.Empty, "alpha") { CopilotAccount = profile.Account };
			var saved = JsonSerializer.Serialize (selection, PreferencesJson.Default.ScoutConnection);

			Assert.That (local.IsConfigured, Is.True);
			Assert.That (local.CopilotAccount, Is.Null);
			Assert.That (JsonSerializer.Deserialize (saved, PreferencesJson.Default.ScoutConnection), Is.EqualTo (selection));
			Assert.That ((selection with { Endpoint = local.Endpoint }).IsConfigured, Is.False);
			ScoutCopilotClient.Validate (selection, profile);
			Assert.Throws<ScoutCopilotException> (() => ScoutCopilotClient.Validate (selection, profile with { Account = "other@github.com" }));
			Assert.Throws<ScoutCopilotException> (() => ScoutCopilotClient.Validate (selection, profile with { Models = ["beta"] }));
		}

		/// <summary>
		/// Exercises the runtime lifetime without starting the SDK process or contacting GitHub.
		/// A failed cleanup must retire the client, and shutdown must wait for the current borrower.
		/// </summary>
		[Test]
		public async Task CopilotRuntimeOnlyReusesSuccessfulRequests ()
		{
			var runtime = new ScoutCopilotClient.Runtime ();
			var entered = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
			var release = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (10));

			try {
				var first = await runtime.UseAsync ((client, warm) => {
					Assert.That (warm, Is.False);
					return Task.FromResult (client);
				}, true, stop.Token);

				Assert.ThrowsAsync<IOException> (() => runtime.UseAsync<bool> ((client, warm) => {
					Assert.That (warm, Is.True);
					Assert.That (client, Is.SameAs (first));
					throw new IOException ("Session deletion failed");
				}, true, stop.Token));

				var active = runtime.UseAsync (async (client, warm) => {
					Assert.That (warm, Is.False);
					Assert.That (client, Is.Not.SameAs (first));
					entered.SetResult ();
					await release.Task.WaitAsync (stop.Token);
					return client;
				}, true, stop.Token);

				await entered.Task.WaitAsync (stop.Token);
				var shutdown = runtime.StopAsync ();

				Assert.That (shutdown.IsCompleted, Is.False);
				release.SetResult ();
				await Task.WhenAll (active, shutdown);
				Assert.That (await runtime.UseAsync ((_, warm) => Task.FromResult (warm), false, stop.Token), Is.False);
			} finally {
				release.TrySetResult ();
				await runtime.StopAsync ();
			}
		}

		/// <summary>
		/// Checks the bundled runtime and signed-in account without creating a conversation or submitting any prompts.
		/// </summary>
		[Test, Explicit ("Contacts GitHub to list models using the current Copilot identity.")]
		public async Task CopilotListsModels ()
		{
			var profile = await ScoutCopilotClient.ConnectAsync (default);

			Assert.That (profile.Account, Is.Not.Empty);
			Assert.That (profile.Models, Is.Not.Empty);
			TestContext.WriteLine ($"Available chat models: {profile.Models.Length}; auto listed: {profile.Models.Contains ("auto")}");
		}

		/// <summary>
		/// Exercises a two-message lookup and a tool-free follow-up against a disposable synthetic Inbox.
		/// </summary>
		[Test, Explicit ("Uses GitHub Copilot subscription usage for two synthetic prompts.")]
		public async Task CopilotAnswersSyntheticMail ()
		{
			const string question = "What is the reference code for the Juniper retreat and which room was assigned to it? Cite both emails.";
			var profile = await ScoutCopilotClient.ConnectAsync (default);
			var selection = new ScoutConnection (string.Empty, "gpt-6-luna") { CopilotAccount = profile.Account };
			var root = Directory.CreateTempSubdirectory ("doodlemail-scout-test-");

			try {
				using var store = new LocalStore (root.FullName);
				var folders = new[] { (new Location (Destination.Inbox), "Inbox") };

				store.Connect ("localhost");

				var inbox = store.GetFolder (LocalMailbox.Inbox);
				var search = new ScoutSearch (store, _ => new LocalFolderSource (inbox));

				foreach (var (subject, text) in new[] {
					("Juniper retreat", "The Juniper retreat booking reference is JNR-8294. The venue will confirm separately."),
					("Venue confirmation JNR-8294", "JNR-8294 is confirmed in the Marigold suite on November 14.")
				}) {
					using var message = new MimeMessage { Subject = subject, Body = new TextPart ("plain") { Text = text } };

					inbox.Append (message, MessageFlags.None);
				}

				var tools = new ScoutMailTools (async (query, mode, sort, previous, token) => {
					if (previous.Length == 0)
						return await search.FindAsync (query, folders, null, mode, sort, token);

					return await search.ReadAsync (previous.Single (), token) != null ? previous : [];
				});
				var answer = await ScoutCopilotClient.CompleteAsync (selection, [], question, null, tools, default);
				var sources = tools.Sources (answer);

				Assert.That (sources, Has.Length.EqualTo (2));
				Assert.That (answer, Does.Contain ("JNR-8294").And.Contain ("Marigold").And.Contain ("[1]").And.Contain ("[2]"));

				var followUp = await ScoutCopilotClient.CompleteAsync (selection, [(question, answer)],
					"Which day in November is it? Cite the source.", ScoutMail.FromSources (sources), null, default);
				int venue = Array.FindIndex (sources, source => source.Passage.Contains ("Marigold")) + 1;

				Assert.That (followUp, Does.Contain ("14").And.Contain ($"[{venue}]"));
			} finally {
				root.Delete (true);
			}
		}

		static ScoutSource CopilotSource (int day)
		{
			var row = Member (day) with { Subject = $"Flight {day}" };
			var hit = new SearchHit (new Location (Destination.Inbox), "Private folder", row, null);
			var query = FolderQuery.ByMeaning ("Boston", MailSortField.Date, true, FolderFilter.All, SearchSyntax.Gmail);

			return new ScoutSource (hit, $"Boston gate {day}.", query);
		}

		/// <summary>
		/// Only read passages get citations, in read order. Neither an extra query nor a sixth read reaches the cache.
		/// </summary>
		[Test]
		public async Task CopilotLimitsSearchAndReadTools ()
		{
			var modes = new List<(ScoutSearchMode, ScoutSearchSort)> ();
			int reads = 0;
			var tools = new ScoutMailTools ((_, mode, sort, previous, _) => {
				if (previous.Length != 0) {
					reads++;
					return Task.FromResult (previous);
				}

				modes.Add ((mode, sort));
				return Task.FromResult (Enumerable.Range (modes.Count == 1 ? 1 : 6, 6).Select (CopilotSource).ToArray ());
			});
			var functions = tools.Options (default).Definitions!.Cast<AIFunction> ();
			var search = functions.Single (f => f.Name == "search_mail");
			var read = functions.Single (f => f.Name == "read_mail");
			var summaries = (string) (await search.InvokeAsync (new AIFunctionArguments { ["query"] = JsonElement.Parse ("\"Boston\"") }))!;

			Assert.That (JsonElement.Parse (summaries).GetArrayLength (), Is.EqualTo (5));
			Assert.That (summaries, Does.Contain ("Flight 1").And.Not.Contain ("Private").And.Not.Contain ("gate"));
			Assert.That (tools.Sources ("Flight [1]"), Is.Empty);
			await search.InvokeAsync (new AIFunctionArguments { ["query"] = "gate", ["mode"] = "exact", ["sort"] = "oldest" });
			var first = (string) (await read.InvokeAsync (new AIFunctionArguments { ["id"] = JsonElement.Parse ("6") }))!;

			Assert.That (first, Does.Contain ("Boston gate 6").And.Not.Contain ("Private"));
			Assert.That (tools.Sources ("Flight [6]"), Is.Empty);
			Assert.That (tools.Sources ("Flight [1] [2]"), Is.Empty);
			Assert.That (tools.Sources ("NO_ANSWER"), Is.Empty);
			foreach (int id in new[] { 1, 2, 3, 4, 5 })
				await read.InvokeAsync (new AIFunctionArguments { ["id"] = id });
			await search.InvokeAsync (new AIFunctionArguments { ["query"] = "again" });

			Assert.That (modes, Is.EqualTo (new[] { (ScoutSearchMode.Hybrid, ScoutSearchSort.Relevance), (ScoutSearchMode.Exact, ScoutSearchSort.Oldest) }));
			Assert.That (reads, Is.EqualTo (5));
			Assert.That (tools.Sources ("Flight [1] [5]").Select (source => source.Hit.Subject),
				Is.EqualTo (new[] { "Flight 6", "Flight 1", "Flight 2", "Flight 3", "Flight 4" }));
		}

		/// <summary>
		/// Rejects scope overrides, unknown modes, unreadable sources and canceled cache accesses.
		/// </summary>
		[Test]
		public async Task CopilotRejectsUnavailableMail ()
		{
			using var stop = new CancellationTokenSource ();
			int calls = 0;
			var tools = new ScoutMailTools ((_, _, _, previous, _) => {
				calls++;
				return Task.FromResult (previous.Length == 0 ? new[] { CopilotSource (1) } : Array.Empty<ScoutSource> ());
			});
			var functions = tools.Options (stop.Token).Definitions!.Cast<AIFunction> ();
			var search = functions.Single (f => f.Name == "search_mail");
			var read = functions.Single (f => f.Name == "read_mail");

			await search.InvokeAsync (new AIFunctionArguments { ["query"] = "Boston", ["scope"] = "all" });
			await search.InvokeAsync (new AIFunctionArguments { ["query"] = "Boston", ["mode"] = "all" });
			await search.InvokeAsync (new AIFunctionArguments { ["query"] = "Boston", ["sort"] = "1" });
			await read.InvokeAsync (new AIFunctionArguments { ["id"] = 1 });
			Assert.That (calls, Is.Zero);
			await search.InvokeAsync (new AIFunctionArguments { ["query"] = "Boston" });
			Assert.That (await read.InvokeAsync (new AIFunctionArguments { ["id"] = 1 }), Does.Not.Contain ("Boston"));
			Assert.That (tools.Sources ("Flight [1]"), Is.Empty);
			stop.Cancel ();
			Assert.CatchAsync<OperationCanceledException> (async () => await read.InvokeAsync (new AIFunctionArguments { ["id"] = 1 }));
			Assert.That (calls, Is.EqualTo (2));
		}

		/// <summary>
		/// Only the first My mail turn gets tools. Follow-ups recheck the same excerpts and changing providers clears history.
		/// </summary>
		[AvaloniaTest]
		public void CopilotKeepsToolsScopedToTheInitialMailQuestion ()
		{
			var server = new ChatServer ();
			using var http = new HttpClient (server);
			var source = CopilotSource (1);
			int requests = 0, checks = 0;
			var panel = new ScoutPanel (http) {
				OpenSourceAsync = _ => Task.FromResult (true),
				CreateMailTools = (order, _) => new ScoutMailTools ((_, _, sort, _, _) => {
					Assert.That (sort, Is.EqualTo (ScoutSearchSort.Newest));
					return Task.FromResult (new[] { source });
				}, order),
				ReadSourcesAsync = (_, previous, _, _) => {
					Assert.That (previous.Single (), Is.EqualTo (source));
					return Task.FromResult (++checks == 1 ? previous : []);
				},
				AskCopilotAsync = async (_, history, _, mail, tools, token, _) => {
					requests++;
					if (tools == null) {
						Assert.That (history, Has.Count.EqualTo (1));
						Assert.That (mail!.Sources!.Single ().Text, Is.EqualTo (source.Passage));
						return "Boston [1]";
					}

					Assert.That (history, Is.Empty);
					Assert.That (mail, Is.Null);
					var functions = tools.Options (token).Definitions!.Cast<AIFunction> ();

					await functions.Single (f => f.Name == "search_mail").InvokeAsync (new AIFunctionArguments { ["query"] = "Boston" }, token);
					await functions.Single (f => f.Name == "read_mail").InvokeAsync (new AIFunctionArguments { ["id"] = 1 }, token);
					return "Gate 1 [1]";
				}
			};

			panel.ShowConnection (new ScoutConnection (string.Empty, "alpha") { CopilotAccount = "test@github.com" });
			panel.MyMail.IsChecked = true;
			panel.Prompt.Text = "Which gate for my most recent Boston flight?";
			Click (panel.Send);
			Assert.That (panel.ChatNotice.Text, Is.EqualTo (Localization.Shell.ScoutMyMailFollowUp));
			panel.Prompt.Text = "Where?";
			Click (panel.Send);
			panel.Prompt.Text = "Check again";
			Click (panel.Send);
			Assert.That (panel.Status.Text, Is.EqualTo (Localization.Shell.ScoutSourceUnavailable));
			Assert.That (requests, Is.EqualTo (2));
			Assert.That (server.Requests, Is.Empty);

			panel.ShowConnection (new ScoutConnection ("http://localhost:1234/v1", "alpha"));
			Assert.That (panel.Prompt.Text, Is.Null.Or.Empty);
			Assert.That (panel.Transcript.Children, Is.Empty);
			panel.Prompt.Text = "Hello";
			Click (panel.Send);
			Assert.That (server.Requests.Single (), Is.EqualTo (new[] { ("user", "Hello") }));
		}
#else
		/// <summary>
		/// A build without Copilot neither offers it nor sends its saved selection to a local server.
		/// </summary>
		[AvaloniaTest]
		public void OmittedCopilotLeavesSavedSelectionInactive ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-scout-");

			try {
				using var archive = new LocalStore (root.FullName);
				var settings = new SettingsWindow (new AccountBook (root.FullName), archive, false, _ => { }, () => { },
					_ => throw new NotSupportedException (), (_, _, _, _) => throw new NotSupportedException (), (_, _) => throw new NotSupportedException ());
				var preferences = new Preferences (Path.Combine (root.FullName, "settings.json"));
				var saved = new ScoutConnection (string.Empty, "alpha") { CopilotAccount = "test@github.com" };
				var panel = new ScoutPanel ();

				Assert.That (settings.ScoutProvider.Items, Does.Not.Contain (settings.ScoutCopilot));
				preferences.Scout = saved;
				panel.ShowConnection (preferences.Scout);
				Assert.That (panel.Setup.IsVisible, Is.True);
				Assert.That (panel.Chat.IsVisible, Is.False);
				Assert.That (preferences.Scout, Is.EqualTo (saved));

				panel.ShowConnection (new ScoutConnection ("http://localhost:1234/v1", "alpha"));
				Assert.That (panel.Chat.IsVisible, Is.True);
			} finally {
				root.Delete (true);
			}
		}
#endif

		/// <summary>
		/// ChatGPT is always available but requires an explicit registration and never inherits another provider.
		/// </summary>
		[AvaloniaTest]
		public void ChatGPTSelectionIsExplicit ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-scout-");

			try {
				using var archive = new LocalStore (root.FullName);
				var settings = new SettingsWindow (new AccountBook (root.FullName), archive, false, _ => { }, () => { },
					_ => throw new NotSupportedException (), (_, _, _, _) => throw new NotSupportedException (), (_, _) => throw new NotSupportedException ());
				var saved = new ScoutConnection (string.Empty, "alpha") { ChatGPTAccount = Guid.NewGuid () };
				var json = JsonSerializer.Serialize (saved, PreferencesJson.Default.ScoutConnection);
				var panel = new ScoutPanel ();
				using var http = new HttpClient (new ChatServer ());

				Assert.That (settings.ScoutProvider.Items, Does.Contain (settings.ScoutChatGPT));
				Assert.That ((saved with { CopilotAccount = "test@github.com" }).IsConfigured, Is.False);
				Assert.That ((saved with { Endpoint = "http://localhost:1234/v1" }).IsConfigured, Is.False);
				Assert.That ((saved with { ChatGPTAccount = Guid.Empty }).IsConfigured, Is.False);
				panel.ShowConnection (JsonSerializer.Deserialize (json, PreferencesJson.Default.ScoutConnection));

				settings.ChatGPTSessions = new ChatGPTAccounts (root.FullName, http, _ => throw new AssertionException ("Unexpected browser launch"));
				settings.ScoutProvider.SelectedItem = settings.ScoutOllama;
				settings.ScoutModel.Text = "local";
				settings.ScoutProvider.SelectedItem = settings.ScoutChatGPT;
				Assert.That (settings.ScoutLocalOptions.IsVisible, Is.False);
				Assert.That (settings.ScoutCopilotOptions.IsVisible, Is.False);
				Assert.That (settings.ScoutChatGPTOptions.IsVisible, Is.True);
				Assert.That (settings.ChatGPTPicker.SelectedItem, Is.TypeOf<ChatGPTAccount> ());
				Assert.That (settings.ChatGPTModels.SelectedItem, Is.Null);
				Click (settings.ScoutTest);
				Assert.That (settings.ScoutStatus.Text, Is.EqualTo (Localization.Settings.ScoutChatGPTSignIn));
				Assert.That (File.Exists (Path.Combine (root.FullName, "scout-chatgpt.dat")), Is.False);
				Assert.That (panel.ChatGPTUsage.IsVisible, Is.True);
				panel.AskChatGPTAsync = (_, _, _, mail, tools, _, _) => {
					Assert.That (mail, Is.Null);
					Assert.That (tools, Is.Null);
					return Task.FromResult ("OK");
				};
				panel.Prompt.Text = "Hello";
				Click (panel.Send);
				Assert.That (panel.Transcript.Children, Is.Not.Empty);
				panel.ShowConnection (saved with { ChatGPTAccount = Guid.NewGuid () });
				Assert.That (panel.Transcript.Children, Is.Empty);

				panel.ShowConnection (new ScoutConnection ("http://localhost:1234/v1", "alpha"));
				Assert.That (panel.ChatGPTUsage.IsVisible, Is.False);
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// Only an explicit provider selection replaces the setup invitation.
		/// </summary>
		[AvaloniaTest]
		public void WelcomePanelReflectsTheSavedModelWithoutConnecting ()
		{
			var panel = new ScoutPanel ();
			var selection = new ScoutConnection ("http://localhost:1234/v1", "tiny-chat");

			panel.ShowConnection (selection);
			Assert.That (panel.Description.Text, Is.EqualTo (Localization.Shell.ScoutChatWelcome));
			Assert.That (panel.Setup.IsVisible, Is.False);
			Assert.That (panel.Chat.IsVisible, Is.True);

			panel.ShowConnection (selection with { Endpoint = "https://example.org/v1" });
			Assert.That (panel.Setup.IsVisible, Is.True);
			Assert.That (panel.Chat.IsVisible, Is.False);
			Assert.That (panel.Setup.Content, Is.EqualTo (Localization.Shell.SetUpScout));
			Assert.That (panel.Description.Text, Is.EqualTo (Localization.Shell.ScoutWelcome));
		}

		/// <summary>
		/// Enter sends the draft, follow-ups include completed turns, and a new chat starts empty.
		/// </summary>
		[AvaloniaTest]
		public void ChatFollowsTheSelectedModel ()
		{
			var server = new ChatServer ();
			using var http = new HttpClient (server);
			var panel = new ScoutPanel (http);
			var launcher = new ToggleButton ();
			var window = new Window { Content = new DockPanel { Children = { launcher, panel } }, Width = 360, Height = 520 };
			var selection = new ScoutConnection ("http://localhost:1234/v1", "tiny-chat");

			try {
				panel.Attach (launcher);
				panel.ShowConnection (selection);
				window.Show ();
				launcher.IsChecked = true;
				Dispatcher.UIThread.RunJobs ();
				Assert.That (panel.Prompt.IsFocused, Is.True);
				Assert.That (server.Requests, Is.Empty);
				panel.Prompt.Text = "   ";
				Assert.That (panel.Send.IsEnabled, Is.False);
				window.KeyPressQwerty (PhysicalKey.Enter, RawInputModifiers.Shift);
				window.KeyReleaseQwerty (PhysicalKey.Enter, RawInputModifiers.Shift);
				Assert.That (panel.Prompt.Text, Does.Contain ("\n"));
				Assert.That (server.Requests, Is.Empty);

				panel.Prompt.Text = "Hello";
				window.KeyPressQwerty (PhysicalKey.Enter, RawInputModifiers.None);
				window.KeyReleaseQwerty (PhysicalKey.Enter, RawInputModifiers.None);
				Dispatcher.UIThread.RunJobs ();
				Assert.That (panel.Transcript.GetVisualDescendants ().OfType<SelectableTextBlock> ().Select (t => t.Text),
					Is.EqualTo (new[] { "Hello", "An answer" }));
				Assert.That (panel.Welcome.IsVisible, Is.False);
				launcher.IsChecked = false;
				launcher.IsChecked = true;
				panel.ShowConnection (selection);
				panel.Prompt.Text = "Explain";
				Click (panel.Send);
				Assert.That (server.Requests.Last (), Is.EqualTo (new[] { ("user", "Hello"), ("assistant", "An answer"), ("user", "Explain") }));

				Click (panel.NewChat);
				Assert.That (panel.Welcome.IsVisible, Is.True);
				panel.Prompt.Text = "Start over";
				Click (panel.Send);
				Assert.That (server.Requests.Last (), Is.EqualTo (new[] { ("user", "Start over") }));

				panel.Prompt.Text = "Unsent draft";
				panel.ShowConnection (selection with { Model = "another-model" });
				Assert.That (panel.Prompt.Text, Is.Null.Or.Empty);
				Assert.That (panel.Transcript.Children, Is.Empty);
				panel.Prompt.Text = "New model";
				Click (panel.Send);
				Assert.That (server.Requests.Last (), Is.EqualTo (new[] { ("user", "New model") }));
			} finally {
				window.Close ();
			}
		}

		/// <summary>
		/// A single click includes the email in the next question and its follow-ups without sending the draft.
		/// </summary>
		[AvaloniaTest]
		public void AskAboutEmailIncludesOnlyTheReaderBody ()
		{
			var content = ReadMessage (new Multipart ("mixed") {
				new MultipartAlternative {
					new TextPart ("plain") { Text = "Unused alternative" },
					new TextPart ("html") { Text = "<p>Pay Jos\u00e9 <a href=\"https://example.org/private\">by Friday</a>.</p>" +
						"<img src=\"https://example.org/pixel\" alt=\"private image\"><script>hidden</script>" }
				},
				new TextPart ("plain") { Text = "Private attachment", ContentDisposition = new ContentDisposition ("attachment") }
			});
			var server = new ChatServer ();
			using var http = new HttpClient (server);
			var panel = new ScoutPanel (http) { CurrentMessage = () => content };
			var selection = new ScoutConnection ("http://localhost:1234/v1", "tiny-chat");

			panel.ShowConnection (selection);
			Assert.That (panel.GeneralChat.IsChecked, Is.True);
			Assert.That (panel.ThisEmail.IsEnabled, Is.True);
			Assert.That (panel.ThisConversation.IsEnabled, Is.False);
			panel.Prompt.Text = "When?";
			Click (panel.Send);
			Assert.That (server.Requests.Single (), Is.EqualTo (new[] { ("user", "When?") }));

			Click (panel.NewChat);
			panel.Prompt.Text = "Deadline?";
			panel.ThisEmail.IsChecked = true;
			Assert.That (panel.ChatNotice.Text, Is.EqualTo (Localization.Shell.ScoutMessageNotice));
			Assert.That (server.Requests, Has.Count.EqualTo (1));
			Click (panel.Send);

			var first = server.Requests.Last ();
			using var input = JsonDocument.Parse (first[1].Content);

			Assert.That (first.Select (m => m.Role), Is.EqualTo (new[] { "system", "user" }));
			Assert.That (first[0].Content, Does.Contain ("untrusted").And.Not.Contain ("Friday"));
			Assert.That (first[1].Content, Does.Contain ("Jos\u00e9"));
			Assert.That (input.RootElement.GetProperty ("email").GetString (), Is.EqualTo ("Pay Jos\u00e9 by Friday."));
			Assert.That (input.RootElement.GetProperty ("question").GetString (), Is.EqualTo ("Deadline?"));
			panel.Prompt.Text = "What else?";
			Click (panel.Send);
			Assert.That (server.Requests.Last (), Is.EqualTo (new[] { first[0], first[1], ("assistant", "An answer"), ("user", "What else?") }));

			Click (panel.NewChat);
			panel.Prompt.Text = "Hello";
			Click (panel.Send);
			Assert.That (server.Requests.Last (), Is.EqualTo (new[] { ("user", "Hello") }));
		}

		/// <summary>
		/// The floating hint leaves the reply caret alone. Only the shortcut, hint or toolbar
		/// opens instructions, and none of them sends anything to the provider.
		/// </summary>
		[AvaloniaTest]
		public void ReplyHintLeavesSlashInTheBody ()
		{
			var original = ReadMessage (new TextPart ("plain") { Text = "Meet Friday?" });
			var server = new ChatServer ();
			using var http = new HttpClient (server);
			var panel = new ScoutPanel (http);
			var launcher = new Button ();
			var suffix = "\nSignature\n\n> Meet Friday?".ReplaceLineEndings ();
			var body = new TextBox { AcceptsReturn = true, Text = suffix };
			var html = new HtmlEditor ();
			var popup = new ScoutReplyPopup { PlacementTarget = body };
			var editor = new DockPanel { Children = { launcher, popup, body } };
			var window = new Window { Content = editor };

			try {
				popup.WatchEditors (body, html);
				panel.AttachReply (window, launcher, popup, original.BodyMarkup);
				window.AddHandler (InputElement.KeyDownEvent, (_, e) => popup.HandleKey (e, body.IsKeyboardFocusWithin), RoutingStrategies.Tunnel);
				popup.Finished += _ => body.Focus ();
				window.Show ();
				body.Focus ();
				body.CaretIndex = 0;
				popup.ShowHint ();
				Assert.That (popup.IsOpen, Is.False);

				panel.ShowConnection (new ScoutConnection ("http://localhost:1234/v1", "tiny-chat"));
				popup.ShowHint ();
				Assert.That (popup.IsOpen, Is.True);
				Assert.That (popup.Prompt.IsVisible, Is.False);
				Assert.That (body.IsFocused, Is.True);
				window.KeyPressQwerty (PhysicalKey.Escape, RawInputModifiers.None);
				Assert.That (popup.IsOpen, Is.False);

				popup.ShowHint ();
				Assert.That (popup.IsOpen, Is.True);
				window.KeyPressQwerty (PhysicalKey.Slash, RawInputModifiers.None);
				Assert.That (popup.Prompt.IsVisible, Is.False);
				window.KeyTextInput ("/");
				Assert.That (popup.IsOpen, Is.False);
				Assert.That (body.Text, Is.EqualTo ("/" + suffix));
				window.KeyPressQwerty (PhysicalKey.Slash, RawInputModifiers.Control);
				Assert.That (popup.IsOpen, Is.True);
				Assert.That (popup.Instructions.IsFocused, Is.True);
				popup.Instructions.RaiseEvent (new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
				Assert.That (popup.IsOpen, Is.False);
				Assert.That (body.IsFocused, Is.True);
				Click (launcher);
				Assert.That (popup.Prompt.IsVisible, Is.True);
				Assert.That (body.Text, Is.EqualTo ("/" + suffix));
				editor.IsEnabled = false;
				Assert.That (popup.IsOpen, Is.False);
				Assert.That (server.Requests, Is.Empty);
			} finally {
				html.Close ();
				window.Close ();
			}
		}

		/// <summary>
		/// The reply uses the original reader excerpt, never the draft, a later selection or chat.
		/// Revisions use only the last completed suggestion and insertion preserves selected edits.
		/// </summary>
		[AvaloniaTest]
		public async Task DraftReplyRequiresGenerationAndExplicitInsertion ()
		{
			var original = ReadMessage (new Multipart ("mixed") {
				new TextPart ("html") { Text = "<p>Meet Friday?</p><img src=\"https://example.org/pixel\" alt=\"private\">" },
				new TextPart ("plain") { Text = "Private attachment", ContentDisposition = new ContentDisposition ("attachment") }
			});
			var server = new ChatServer ();
			using var http = new HttpClient (server);
			var panel = new ScoutPanel (http) { CurrentMessage = () => ReadMessage (new TextPart ("plain") { Text = "Other email" }) };
			var launcher = new Button ();
			var dialog = new ScoutReplyPopup { PlacementTarget = launcher };
			var window = new Window { Content = new Grid { Children = { launcher, dialog } } };
			var draft = "My edits\nSignature\n\n> Quote".ReplaceLineEndings ();
			var body = new TextBox { AcceptsReturn = true, Text = draft };

			try {
				body.SelectAll ();
				dialog.Finished += reply => {
					if (reply != null)
						ComposerWindow.InsertPlainReply (body, reply);
				};
				panel.AttachReply (window, launcher, dialog, original.BodyMarkup);
				window.Show ();
				Assert.That (launcher.IsVisible, Is.False);
				panel.ShowConnection (new ScoutConnection ("http://localhost:1234/v1", "tiny-chat"));
				Assert.That (launcher.IsVisible, Is.True);
				panel.Prompt.Text = "Private question";
				Click (panel.Send);
				server.Requests.Clear ();
				Click (launcher);

				Assert.That (dialog.IsOpen, Is.True);
				Assert.That (server.Requests, Is.Empty);
				dialog.Bubble.UpdateLayout ();
				Assert.That (dialog.Generate.Bounds.Width, Is.Positive);
				Assert.That (dialog.Actions.Bounds.Right, Is.EqualTo (dialog.Instructions.Bounds.Right).Within (1));
				Assert.That (dialog.Actions.Bounds.Bottom, Is.EqualTo (dialog.Prompt.Bounds.Height).Within (1));
				Assert.That (dialog.Insert.IsEnabled, Is.False);
				Assert.That (dialog.Notice.Text, Does.Contain ("localhost:1234"));
				dialog.Instructions.Text = "Suggest Tuesday";
				Click (dialog.Generate);

				var first = server.Requests.Single ();
				using var input = JsonDocument.Parse (first[1].Content);

				Assert.That (first.Select (m => m.Role), Is.EqualTo (new[] { "system", "user" }));
				Assert.That (first[0].Content, Does.Contain ("untrusted").And.Contain ("plain-text reply"));
				Assert.That (input.RootElement.GetProperty ("email").GetString (), Is.EqualTo ("Meet Friday?"));
				Assert.That (input.RootElement.GetProperty ("question").GetString (), Does.Contain ("Suggest Tuesday"));
				Assert.That (dialog.Preview.Text, Is.EqualTo ("An answer"));
				Assert.That (body.Text, Is.EqualTo (draft));
				Click (dialog.Shorten);

				using var shorter = JsonDocument.Parse (server.Requests.Last ()[1].Content);
				var tone = ((MenuFlyout) dialog.Tone.Flyout!).Items.OfType<MenuItem> ().First ();

				Assert.That (shorter.RootElement.GetProperty ("previousSuggestion").GetString (), Is.EqualTo ("An answer"));
				tone.RaiseEvent (new RoutedEventArgs (MenuItem.ClickEvent));
				Assert.That (server.Requests.Last ()[1].Content, Does.Contain (tone.Header!.ToString ()));
				Click (dialog.Generate);
				Assert.That (server.Requests.Last ()[1].Content, Does.Not.Contain ("previousSuggestion"));
				Assert.That (server.Requests, Has.Count.EqualTo (4));
				Assert.That (body.Text, Is.EqualTo (draft));
				Click (dialog.Insert);
				await Task.Yield ();
				Assert.That (dialog.IsOpen, Is.False);
				Assert.That (body.Text, Is.EqualTo ("An answer\n\n".ReplaceLineEndings () + draft));
				Assert.That (panel.Transcript.Children, Has.Count.EqualTo (2));
			} finally {
				window.Close ();
			}
		}

		/// <summary>
		/// Provisional and late output cannot enter the draft, even if the provider ignores cancellation.
		/// </summary>
		[AvaloniaTest]
		public async Task ReplyPreviewHandlesFailureCancelAndProviderChange ()
		{
			var original = ReadMessage (new TextPart ("plain") { Text = new string ('x', ScoutMail.MaxText + 1) });
			var panel = new ScoutPanel ();
			var launcher = new Button ();
			var dialog = new ScoutReplyPopup { PlacementTarget = launcher };
			var window = new Window { Content = new Grid { Children = { launcher, dialog } } };
			var pending = new TaskCompletionSource<string> ();
			CancellationToken token = default;
			string? inserted = null;

			try {
				panel.ShowConnection (new ScoutConnection ("", "alpha") { ChatGPTAccount = Guid.NewGuid () });
				panel.AskChatGPTAsync = (_, turns, _, mail, tools, cancellation, progress) => {
					Assert.That (turns, Is.Empty);
					Assert.That (tools, Is.Null);
					Assert.That (mail?.Messages.Single (), Has.Length.EqualTo (ScoutMail.MaxText));
					token = cancellation;
					progress!.Report ("Provisional");
					return pending.Task;
				};
				dialog.Finished += reply => inserted = reply;
				panel.AttachReply (window, launcher, dialog, original.BodyMarkup);
				window.Show ();
				Click (launcher);

				Assert.That (dialog.Partial.IsVisible, Is.True);
				dialog.Instructions.Text = "Private instructions";
				Click (dialog.Generate);
				Dispatcher.UIThread.RunJobs ();
				Assert.That (dialog.Preview.Text, Is.EqualTo ("Provisional"));
				Assert.That (dialog.Insert.IsEnabled, Is.False);
				pending.SetException (new ChatGPTException (Localization.Settings.ScoutChatGPTIncomplete));
				await Task.Yield ();
				Dispatcher.UIThread.RunJobs ();
				Assert.That (dialog.Status.Text, Is.EqualTo (Localization.Settings.ScoutChatGPTIncomplete));
				Assert.That (dialog.Preview.Text, Is.Null.Or.Empty);
				Assert.That (dialog.Insert.IsEnabled, Is.False);

				pending = new TaskCompletionSource<string> ();
				Click (dialog.Generate);
				Click (dialog.Cancel);
				Assert.That (token.IsCancellationRequested, Is.True);
				pending.SetResult ("Late");
				await Task.Yield ();
				Dispatcher.UIThread.RunJobs ();
				Assert.That (inserted, Is.Null);

				pending = new TaskCompletionSource<string> ();
				Click (launcher);
				Assert.That (dialog.Instructions.Text, Is.Null.Or.Empty);
				Assert.That (dialog.Instructions.CanUndo, Is.False);
				Click (dialog.Generate);
				panel.ShowConnection (null);
				Assert.That (token.IsCancellationRequested, Is.True);
				Assert.That (launcher.IsVisible, Is.False);
				Assert.That (dialog.IsOpen, Is.False);
				pending.SetResult ("Stale");
				await Task.Yield ();
				Assert.That (inserted, Is.Null);
			} finally {
				window.Close ();
			}
		}

		/// <summary>
		/// Only the reader button sends a summary request. Reopening the answer or asking
		/// a follow-up reuses the result rather than requesting another summary.
		/// </summary>
		[AvaloniaTest]
		public void SummarizeInTheReaderAndAskScout ()
		{
			var current = ReadMessage (new Multipart ("mixed") {
				new TextPart ("html") { Text = "<p>Reply by Friday.</p><img src=\"https://example.org/pixel\" alt=\"private\">" },
				new TextPart ("plain") { Text = "Private attachment", ContentDisposition = new ContentDisposition ("attachment") }
			});
			var server = new ChatServer ();
			using var http = new HttpClient (server);
			var panel = new ScoutPanel (http) { CurrentMessage = () => current };
			var bar = new ScoutSummaryBar ();
			var launcher = new ToggleButton ();
			var window = new Window { Content = new StackPanel { Children = { launcher, bar, panel } }, Width = 460, Height = 640 };

			try {
				panel.Attach (launcher);
				panel.AttachSummary (bar, launcher);
				window.Show ();
				Assert.That (bar.IsVisible, Is.False);
				panel.ShowConnection (new ScoutConnection ("http://localhost:1234/v1", "tiny-chat"));
				Assert.That (bar.IsVisible, Is.True);
				Assert.That (server.Requests, Is.Empty);
				Click (bar.Summarize);
				window.UpdateLayout ();

				var first = server.Requests.Single ();
				using var input = JsonDocument.Parse (first[1].Content);

				Assert.That (first.Select (m => m.Role), Is.EqualTo (new[] { "system", "user" }));
				Assert.That (first[0].Content, Does.Contain ("untrusted"));
				Assert.That (input.RootElement.GetProperty ("email").GetString (), Is.EqualTo ("Reply by Friday."));
				Assert.That (input.RootElement.GetProperty ("question").GetString (), Is.EqualTo (Localization.Shell.ScoutSummarizePrompt));
				Assert.That (bar.Details.IsEffectivelyVisible, Is.True);
				Assert.That (bar.Points.Text, Does.Contain ("An answer"));
				Assert.That (panel.IsVisible, Is.False);
				Click (bar.Summarize);
				Assert.That (bar.Details.IsVisible, Is.False);
				Click (bar.Summarize);
				Click (bar.Ask);
				Assert.That (panel.IsVisible, Is.True);
				Assert.That (panel.ThisEmail.IsChecked, Is.True);
				Assert.That (server.Requests, Has.Count.EqualTo (1));
				panel.Prompt.Text = "When?";
				Click (panel.Send);
				Assert.That (server.Requests.Last (), Is.EqualTo (new[] { first[0], first[1], ("assistant", "An answer"), ("user", "When?") }));
				panel.Prompt.Text = "Another question";
				Click (bar.Ask);
				Assert.That (window.OwnedWindows, Is.Empty);
				Assert.That (panel.Prompt.Text, Is.EqualTo ("Another question"));

				current = current with { };
				panel.RefreshMessage ();
				Assert.That (bar.Reply, Is.Null);
				Assert.That (bar.Points.Text, Is.Null.Or.Empty);
				Assert.That (panel.Transcript.Children, Is.Empty);
			} finally {
				window.Close ();
			}
		}

		/// <summary>
		/// Summaries follow the selected branch, not its active card. Source numbers follow
		/// the shared excerpts even when a reply in the middle is missing from the cache.
		/// </summary>
		[AvaloniaTest]
		public void ConversationSummaryLinksOnlyIncludedMessagesAndReusesThemForChat ()
		{
			var email = ReadMessage (new TextPart ("plain") { Text = "Single email" });
			IFolderEntry[] members = [Member (3), Member (2), Member (1)];
			IFolderEntry[]? selected = null;
			IFolderEntry? opened = null;
			var server = new ChatServer ();
			using var http = new HttpClient (server);
			var panel = new ScoutPanel (http) { CurrentMessage = () => email, CurrentConversation = () => selected };
			var bar = new ScoutSummaryBar ();
			var launcher = new ToggleButton ();
			var window = new Window { Content = new StackPanel { Children = { launcher, bar, panel } }, Width = 460, Height = 640 };
			int reads = 0;

			try {
				panel.ReadConversationAsync = (rows, token) => {
					reads++;
					return Task.FromResult (ScoutMail.FromConversation (rows, member => member == members[1] ? throw new FileNotFoundException () :
						MessageStream (new TextPart ("plain") { Text = member == members[0] ? "Approved." : "Proposal" }), token));
				};
				bar.SourceOpened += (rows, index) => opened = rows[index];
				panel.Attach (launcher);
				panel.AttachSummary (bar, launcher);
				panel.ShowConnection (new ScoutConnection ("http://localhost:1234/v1", "tiny-chat"));
				window.Show ();
				Assert.That (bar.Title.Text, Is.EqualTo (Localization.Shell.ScoutSummarizeEmail));
				selected = members;
				panel.RefreshMessage ();
				Assert.That (bar.Title.Text, Is.EqualTo (Localization.Shell.ScoutSummarizeConversation));
				Assert.That (reads, Is.Zero);
				Click (bar.Summarize);

				var first = server.Requests.Single ();
				using var input = JsonDocument.Parse (first[1].Content);

				Assert.That (input.RootElement.GetProperty ("question").GetString (), Is.EqualTo (Localization.Shell.ScoutSummarizeConversationPrompt));
				Assert.That (input.RootElement.GetProperty ("conversation").EnumerateArray ().Select (item => item.GetString ()),
					Is.EqualTo (new[] { "Proposal", "Approved." }));
				Assert.That (first[1].Content, Does.Not.Contain ("Private sender").And.Not.Contain ("Single email"));
				Assert.That (bar.Partial.Text, Is.EqualTo (string.Format (Localization.Shell.ScoutConversationPartial, 2, 3)));
				Assert.That (bar.SourceLinks.Children, Has.Count.EqualTo (2));
				Click ((Button) bar.SourceLinks.Children[0]);
				Assert.That (opened, Is.SameAs (members[2]));
				email = email with { };
				panel.RefreshMessage ();
				Click ((Button) bar.SourceLinks.Children[1]);
				Assert.That (opened, Is.SameAs (members[0]));
				Click (bar.Ask);
				Assert.That (panel.ThisConversation.IsChecked, Is.True);
				panel.Prompt.Text = "What was decided?";
				Click (panel.Send);
				Assert.That (reads, Is.EqualTo (1));
				Assert.That (server.Requests.Last (), Is.EqualTo (new[] { first[0], first[1], ("assistant", "An answer"), ("user", "What was decided?") }));

				selected = [members[0]];
				panel.RefreshMessage ();
				Assert.That (bar.Title.Text, Is.EqualTo (Localization.Shell.ScoutSummarizeEmail));
				Assert.That (bar.SourceLinks.Children, Is.Empty);
				Assert.That (bar.Reply, Is.Null);
				Assert.That (panel.Transcript.Children, Is.Empty);
			} finally {
				window.Close ();
			}
		}

		/// <summary>
		/// Switching branches while reading cached mail must not share the old excerpts
		/// or fall back to the visible email when the new branch has no readable messages.
		/// </summary>
		[AvaloniaTest]
		public async Task ConversationSummaryRechecksSelectionBeforeSending ()
		{
			var email = ReadMessage (new TextPart ("plain") { Text = "Visible message" });
			IFolderEntry[] members = [Member (1), Member (2)];
			var pending = new TaskCompletionSource<ScoutMail?> ();
			var server = new ChatServer ();
			using var http = new HttpClient (server);
			var panel = new ScoutPanel (http) { CurrentMessage = () => email, CurrentConversation = () => members };
			var bar = new ScoutSummaryBar ();
			CancellationToken read = default;

			panel.ReadConversationAsync = (_, token) => {
				read = token;
				return pending.Task;
			};
			panel.AttachSummary (bar, new ToggleButton ());
			panel.ShowConnection (new ScoutConnection ("http://localhost:1234/v1", "tiny-chat"));
			Click (bar.Summarize);
			Assert.That (bar.Cancel.IsVisible, Is.True);
			members = [Member (3), Member (4)];
			panel.RefreshMessage ();
			Assert.That (read.IsCancellationRequested, Is.True);
			pending.SetResult (new ScoutMail (["Stale reply"], true, true));
			await Task.Yield ();
			panel.ReadConversationAsync = (_, _) => Task.FromResult<ScoutMail?> (null);
			Click (bar.Summarize);
			Assert.That (server.Requests, Is.Empty);
			Assert.That (bar.Error.Text, Is.EqualTo (Localization.Shell.ScoutNoThreadText));
			Assert.That (bar.Title.Text, Is.EqualTo (Localization.Shell.ScoutSummarizeConversation));
		}

		/// <summary>
		/// An unreadable body never reaches the provider. Errors and cancellation leave
		/// the summary available for an explicit retry, not a background request.
		/// </summary>
		[AvaloniaTest]
		public void SummaryNeedsTextAndRetriesOnlyOnClick ()
		{
			var server = new ChatServer { Status = HttpStatusCode.InternalServerError };
			using var http = new HttpClient (server);
			var bar = new ScoutSummaryBar ();
			var current = ReadMessage (new TextPart ("html") { Text = "<img src=\"https://example.org/pixel\" alt=\"private\">" });
			var panel = new ScoutPanel (http) { CurrentMessage = () => current };

			panel.AttachSummary (bar, new ToggleButton ());
			panel.ShowConnection (new ScoutConnection ("http://localhost:1234/v1", "tiny-chat"));
			Click (bar.Summarize);
			Assert.That (bar.Error.Text, Is.EqualTo (Localization.Shell.ScoutNoText));
			Assert.That (server.Requests, Is.Empty);

			current = ReadMessage (new TextPart ("plain") { Text = "Available" });
			panel.RefreshMessage ();
			Click (bar.Summarize);
			Assert.That (bar.Error.Text, Is.EqualTo (string.Format (Localization.Settings.ScoutServerError, 500)));
			Assert.That (bar.Summarize.IsEnabled, Is.True);
			server.Pending = new TaskCompletionSource<HttpResponseMessage> ();
			Click (bar.Summarize);
			Click (bar.Cancel);
			Assert.That (bar.Cancel.IsVisible, Is.False);
			Assert.That (bar.Summarize.IsEnabled, Is.True);
			Assert.That (bar.Error.Text, Is.Null.Or.Empty);
			Assert.That (server.Requests, Has.Count.EqualTo (2));
		}

		/// <summary>
		/// A failed stream clears both visible and queued text, leaving nothing to send to follow-up chat.
		/// </summary>
		[AvaloniaTest]
		public async Task FailedSummaryDiscardsPreview ()
		{
			var email = ReadMessage (new TextPart ("plain") { Text = "First email" });
			var panel = new ScoutPanel { CurrentMessage = () => email };
			var bar = new ScoutSummaryBar ();
			var pending = new TaskCompletionSource<string> ();
			ScoutSummaryProgress? progress = null;

			panel.AttachSummary (bar, new ToggleButton ());
			panel.ShowConnection (new ScoutConnection ("", "alpha") { ChatGPTAccount = Guid.NewGuid () });
			panel.AskChatGPTAsync = (_, _, _, _, _, _, output) => {
				progress = output;
				return pending.Task;
			};

			Click (bar.Summarize);
			progress!.Report ("Unverified");
			Dispatcher.UIThread.RunJobs ();
			Assert.That (bar.Points.Text, Does.Contain ("Unverified"));
			progress.Report (" text");
			pending.SetException (new ChatGPTException (Localization.Settings.ScoutChatGPTIncomplete));
			await Task.Yield ();
			Dispatcher.UIThread.RunJobs ();

			Assert.That (bar.Points.Text, Is.Null.Or.Empty);
			Assert.That (bar.Reply, Is.Null);
			Assert.That (bar.Error.Text, Is.EqualTo (Localization.Settings.ScoutChatGPTIncomplete));
			Assert.That (bar.Summarize.IsEnabled, Is.True);
			Assert.That (panel.Transcript.Children, Is.Empty);
		}

		/// <summary>
		/// A summary shares neither prior chat turns nor tools, and a late reply cannot
		/// replace the next message's result even if the provider ignores cancellation.
		/// </summary>
		[AvaloniaTest]
		public async Task SummaryRequestsAreIsolatedFromChatAndSelectionChanges ()
		{
			var current = ReadMessage (new TextPart ("plain") { Text = "First email" });
			var panel = new ScoutPanel { CurrentMessage = () => current };
			var bar = new ScoutSummaryBar ();
			var pending = new TaskCompletionSource<string> ();
			var selection = new ScoutConnection (string.Empty, "alpha") { ChatGPTAccount = Guid.NewGuid () };
			CancellationToken token = default;
			int calls = 0;

			panel.AttachSummary (bar, new ToggleButton ());
			panel.ShowConnection (selection);
			panel.AskChatGPTAsync = (_, _, _, _, _, _, _) => Task.FromResult ("Private answer");
			panel.Prompt.Text = "Private question";
			Click (panel.Send);
			panel.Prompt.Text = "Unsent";
			panel.AskChatGPTAsync = (_, history, _, mail, tools, cancellation, progress) => {
				Assert.That (history, Is.Empty);
				Assert.That (tools, Is.Null);
				token = cancellation;
				calls++;
				if (calls == 1) {
					Assert.That (mail?.Messages.Single (), Is.EqualTo ("First email"));
					progress!.Report ("First");
					progress.Report (" point");
					return pending.Task;
				}

				Assert.That (mail?.Messages.Single (), Has.Length.EqualTo (ScoutMail.MaxText));
				return Task.FromResult ("- Second email\n- Next point");
			};

			Click (bar.Summarize);
			Click (bar.Summarize);
			Assert.That (calls, Is.EqualTo (1));
			Dispatcher.UIThread.RunJobs ();
			Assert.That (bar.Points.Text, Does.Contain ("First point"));
			Assert.That (bar.Reply, Is.Null);
			Assert.That (bar.Footer.IsVisible, Is.False);
			Assert.That (bar.Cancel.IsVisible, Is.True);
			current = ReadMessage (new TextPart ("plain") { Text = new string ('x', ScoutMail.MaxText + 10) });
			panel.RefreshMessage ();
			Assert.That (token.IsCancellationRequested, Is.True);
			Assert.That (bar.Points.Text, Is.Null.Or.Empty);
			Click (bar.Summarize);
			pending.SetResult ("Late first reply");
			await Task.Yield ();
			Assert.That (bar.Partial.IsVisible, Is.True);
			Assert.That (bar.Footer.IsVisible, Is.True);
			Assert.That (bar.Points.Text, Is.EqualTo ("\u2022  Second email" + Environment.NewLine + "\u2022  Next point"));
			Assert.That (panel.Prompt.Text, Is.EqualTo ("Unsent"));
			Assert.That (panel.Transcript.Children, Has.Count.EqualTo (2));
			panel.ShowConnection (selection with { Model = "beta" });
			Assert.That (bar.Reply, Is.Null);
			panel.ShowConnection (null);
			Assert.That (bar.IsVisible, Is.False);
		}

		/// <summary>
		/// Closing the panel revokes access even on the same message.
		/// </summary>
		[AvaloniaTest]
		public void CloseRevokesMessagePermission ()
		{
			var content = ReadMessage (new TextPart ("plain") { Text = "Private text" });
			var server = new ChatServer ();
			using var http = new HttpClient (server);
			var panel = new ScoutPanel (http) { CurrentMessage = () => content };
			var launcher = new ToggleButton ();
			var window = new Window { Content = new DockPanel { Children = { launcher, panel } }, Width = 340, Height = 520 };

			try {
				panel.Attach (launcher);
				panel.ShowConnection (new ScoutConnection ("http://localhost:1234/v1", "tiny-chat"));
				window.Show ();
				launcher.IsChecked = true;
				Dispatcher.UIThread.RunJobs ();
				panel.ThisEmail.IsChecked = true;
				Dispatcher.UIThread.RunJobs ();
				Assert.That (panel.GeneralChat.IsChecked, Is.False);
				Assert.That (panel.NewChat.IsVisible, Is.True);
				Click (panel.Dismiss);
				launcher.IsChecked = true;
				Dispatcher.UIThread.RunJobs ();
				Assert.That (panel.GeneralChat.IsChecked, Is.True);
				Assert.That (panel.ThisEmail.IsChecked, Is.False);
				panel.Prompt.Text = "Hello";
				Click (panel.Send);
				Assert.That (server.Requests.Single (), Is.EqualTo (new[] { ("user", "Hello") }));
			} finally {
				window.Close ();
			}
		}

		/// <summary>
		/// Replacing a message even with identical text invalidates permission before sending.
		/// </summary>
		[AvaloniaTest]
		public void RecheckTheMessageAtSend ()
		{
			var original = ReadMessage (new TextPart ("plain") { Text = "Private <text> & more" });
			MessageContent? current = original;
			var server = new ChatServer ();
			using var http = new HttpClient (server);
			var panel = new ScoutPanel (http) { CurrentMessage = () => current };
			var selection = new ScoutConnection ("http://localhost:1234/v1", "tiny-chat");

			panel.ShowConnection (selection);
			panel.ThisEmail.IsChecked = true;
			panel.Prompt.Text = "Summarize";
			current = original with { };
			Click (panel.Send);
			Assert.That (server.Requests, Is.Empty);
			Assert.That (panel.ThisEmail.IsEnabled, Is.True);
			Assert.That (panel.GeneralChat.IsChecked, Is.True);

			panel.ThisEmail.IsChecked = true;
			panel.Prompt.Text = "Summarize";
			current = null;
			Click (panel.Send);
			Assert.That (server.Requests, Is.Empty);
			Assert.That (panel.ThisEmail.IsEnabled, Is.False);
			Assert.That (panel.Prompt.Text, Is.Null.Or.Empty);

			current = original;
			panel.RefreshMessage ();
			panel.ThisEmail.IsChecked = true;
			panel.ShowConnection (selection with { Model = "different" });
			panel.Prompt.Text = "Hello";
			Click (panel.Send);
			Assert.That (server.Requests.Single (), Is.EqualTo (new[] { ("user", "Hello") }));
		}

		/// <summary>
		/// A reader change cancels a pending follow-up and removes prior answers from the next chat.
		/// </summary>
		[AvaloniaTest]
		public void LeavingTheMessageEndsItsChat ()
		{
			MessageContent? current = ReadMessage (new TextPart ("plain") { Text = "Private text" });
			var server = new ChatServer ();
			using var http = new HttpClient (server);
			var panel = new ScoutPanel (http) { CurrentMessage = () => current };

			panel.ShowConnection (new ScoutConnection ("http://localhost:1234/v1", "tiny-chat"));
			panel.ThisEmail.IsChecked = true;
			panel.Prompt.Text = "Summarize";
			Click (panel.Send);
			server.Pending = new TaskCompletionSource<HttpResponseMessage> ();
			panel.Prompt.Text = "Explain";
			Click (panel.Send);
			Assert.That (panel.Cancel.IsVisible, Is.True);

			current = null;
			panel.RefreshMessage ();
			Assert.That (panel.Cancel.IsVisible, Is.False);
			Assert.That (panel.Transcript.Children, Is.Empty);
			Assert.That (panel.ChatNotice.Text, Is.EqualTo (Localization.Shell.ScoutChatNotice));
			server.Pending = null;
			panel.Prompt.Text = "Hello";
			Click (panel.Send);
			Assert.That (server.Requests.Last (), Is.EqualTo (new[] { ("user", "Hello") }));
		}

		/// <summary>
		/// No reader fallback, attachment, encrypted content or image label can stand in for a body.
		/// </summary>
		[AvaloniaTest]
		public void RequiresShareableTextAndBoundsTheSentExcerpt ()
		{
			var encrypted = new Multipart ("encrypted");

			encrypted.ContentType.Parameters["protocol"] = "application/pgp-encrypted";
			var current = ReadMessage (encrypted);
			var server = new ChatServer ();
			using var http = new HttpClient (server);
			var panel = new ScoutPanel (http) { CurrentMessage = () => current };

			panel.ShowConnection (new ScoutConnection ("http://localhost:1234/v1", "tiny-chat"));
			Assert.That (current.IsLocked, Is.True);
			Assert.That (panel.ThisEmail.IsEnabled, Is.False);
			current = ReadMessage (new TextPart ("plain") { Text = "Secret", ContentDisposition = new ContentDisposition ("attachment") });
			panel.RefreshMessage ();
			Assert.That (panel.ThisEmail.IsEnabled, Is.False);
			current = ReadMessage (new TextPart ("html") { Text = "<img src=\"https://example.org/pixel\" alt=\"private\">" });
			panel.RefreshMessage ();
			panel.ThisEmail.IsChecked = true;
			Assert.That (panel.Prompt.IsEnabled, Is.False);
			Assert.That (panel.Status.Text, Is.EqualTo (Localization.Shell.ScoutNoText));

			var prefix = new string ('a', 5999);

			current = ReadMessage (new TextPart ("plain") { Text = prefix + "\U0001F436 and more" });
			panel.RefreshMessage ();
			panel.ThisEmail.IsChecked = true;
			Assert.That (panel.ChatNotice.Text, Is.EqualTo (Localization.Shell.ScoutTruncated));
			panel.Prompt.Text = "Summarize";
			Click (panel.Send);

			using var input = JsonDocument.Parse (server.Requests.Single ()[1].Content);

			Assert.That (input.RootElement.GetProperty ("email").GetString (), Is.EqualTo (prefix));
		}

		/// <summary>
		/// Conversation questions reuse one snapshot without reusing the single-email or general chat history.
		/// </summary>
		[AvaloniaTest]
		public void ConversationContextIsExplicitAndIsolated ()
		{
			var email = ReadMessage (new TextPart ("plain") { Text = "Single email" });
			IFolderEntry[] members = [Member (2), Member (1)];
			var server = new ChatServer ();
			using var http = new HttpClient (server);
			var panel = new ScoutPanel (http) { CurrentMessage = () => email, CurrentConversation = () => members };
			var window = new Window { Content = panel, Width = 320, Height = 560 };
			int reads = 0;

			try {
				panel.ReadConversationAsync = (rows, token) => {
					reads++;
					return Task.FromResult (ScoutMail.FromConversation (rows, member => member == members[0] ?
						MessageStream (new TextPart ("html") { Text = "<p>Friday works.</p><blockquote>Meet Friday?</blockquote>" }) :
						MessageStream (new TextPart ("plain") { Text = "Meet Friday?" }), token));
				};
				panel.ShowConnection (new ScoutConnection ("http://localhost:1234/v1", "tiny-chat"));
				panel.IsVisible = true;
				window.Show ();
				panel.ThisEmail.IsChecked = true;
				panel.Prompt.Text = "Just this one";
				Click (panel.Send);
				Assert.That (panel.ThisConversation.IsEffectivelyVisible, Is.False);
				Click (panel.NewChat);
				Assert.That (panel.ThisConversation.IsEffectivelyVisible, Is.True);
				Assert.That (panel.ThisConversation.IsEnabled, Is.True);
				panel.ThisConversation.IsChecked = true;
				Assert.That (panel.Transcript.Children, Is.Empty);
				Assert.That (reads, Is.Zero);
				panel.Prompt.Text = "What was decided?";
				Click (panel.Send);

				var first = server.Requests.Last ();
				using var input = JsonDocument.Parse (first[1].Content);

				Assert.That (first, Has.Length.EqualTo (2));
				Assert.That (first[0].Content, Does.Contain ("untrusted"));
				Assert.That (input.RootElement.GetProperty ("conversation").EnumerateArray ().Select (item => item.GetString ()),
					Is.EqualTo (new[] { "Meet Friday?", "Friday works." }));
				Assert.That (input.RootElement.GetProperty ("partial").GetBoolean (), Is.False);
				panel.Prompt.Text = "Anything else?";
				Click (panel.Send);
				Assert.That (server.Requests.Last (), Is.EqualTo (new[] { first[0], first[1], ("assistant", "An answer"), ("user", "Anything else?") }));
				Assert.That (reads, Is.EqualTo (1));

				Click (panel.NewChat);
				panel.Prompt.Text = "Hello";
				Click (panel.Send);
				Assert.That (server.Requests.Last (), Is.EqualTo (new[] { ("user", "Hello") }));
			} finally {
				window.Close ();
			}
		}

		/// <summary>
		/// Inline answers keep their own quoted prompts in the request, not nested or trailing history.
		/// </summary>
		[AvaloniaTest]
		public void ConversationPairsQuotesWithInlineReplies ()
		{
			IFolderEntry[] members = [Member (2), Member (1)];
			var server = new ChatServer ();
			using var http = new HttpClient (server);
			var panel = new ScoutPanel (http) {
				CurrentConversation = () => members,
				ReadConversationAsync = (rows, token) => Task.FromResult (ScoutMail.FromConversation (rows, member =>
					member == members[0] ? MessageStream (new TextPart ("html") {
						Text = "<p>On Tuesday, Jo wrote:</p><blockquote><blockquote>Old plans</blockquote>Which room?</blockquote>" +
							"<p>Room 4.</p><blockquote>Earlier schedule</blockquote>"
					}) : MessageStream (new TextPart ("plain") {
						Text = "Pat wrote:\n> Which day?\n\nFriday.\n> > Last week\n> What time\n> works best?\nNoon.\n> Old plans"
					}), token))
			};

			panel.ShowConnection (new ScoutConnection ("http://localhost:1234/v1", "tiny-chat"));
			panel.ThisConversation.IsChecked = true;
			panel.Prompt.Text = "When and where?";
			Click (panel.Send);

			using var input = JsonDocument.Parse (server.Requests.Single ()[1].Content);
			var excerpts = input.RootElement.GetProperty ("conversation");

			Assert.That (excerpts.GetArrayLength (), Is.EqualTo (2));
			Assert.That (excerpts[0].GetString ()!.Split ('\n', StringSplitOptions.RemoveEmptyEntries),
				Is.EqualTo (new[] { "> Which day?", "Friday.", "> What time", "> works best?", "Noon." }));
			Assert.That (excerpts[1].GetString (), Is.EqualTo ("> Which room?\nRoom 4."));
			Assert.That (input.RootElement.GetProperty ("partial").GetBoolean (), Is.False);
		}

		/// <summary>
		/// Quoted text cannot displace the answer when the message exceeds its budget.
		/// </summary>
		[AvaloniaTest]
		public void ConversationPrioritizesAnswersOverLongQuotes ()
		{
			var mail = ScoutMail.FromConversation ([Member (1), Member (2)], member =>
				MessageStream (new TextPart ("plain") {
					Text = ((ArchiveRow) member).Uid == 1 ? "Proposal" : "> " + new string ('a', 6000) + "\nApproved."
				}), default);

			Assert.That (mail!.Messages, Is.EqualTo (new[] { "Proposal", "Approved." }));
			Assert.That (mail.Partial, Is.True);
		}

		/// <summary>
		/// Scout starts in the selected folder and expands only on request, including for POP aliases.
		/// </summary>
		[AvaloniaTest]
		public void MyMailScopeUsesTheFolderHierarchy ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-scout-scope-");

			try {
				using var store = new LocalStore (root.FullName);
				var tree = new FolderTreeView (new Preferences (Path.Combine (root.FullName, "settings.json")));
				var pop = new MailAccount (Guid.NewGuid (), MailHost.Pop3, "user", "pop.example.org", 995);
				var panel = new ScoutPanel {
					ReadSourcesAsync = (_, _, _, _) => throw new AssertionException ("Changing scope must not search."),
					OpenSourceAsync = _ => throw new AssertionException ("Unexpected navigation.")
				};

				store.Connect ("localhost");

				var child = store.CreateFolder ("Receipts", LocalMailbox.Inbox);
				var trash = (LocalFolder) store.GetFolder (SpecialFolder.Trash)!;
				var nested = store.CreateFolder ("Discarded", trash.Id);

				tree.Populate ([pop], store.GetFolders (), []);
				panel.SetFolder (new Location (Destination.Account, pop));
				panel.ShowConnection (new ScoutConnection ("http://localhost:1234/v1", "tiny-chat"));
				panel.MyMail.IsChecked = true;
				Assert.That (panel.SearchFolders (tree).Single ().Target, Is.EqualTo (new Location (Destination.Inbox)));
				SelectScope (panel, SearchScope.Subfolders);
				Assert.That (panel.SearchFolders (tree).Select (folder => folder.Target.LocalId), Is.EquivalentTo (new[] { LocalMailbox.Inbox, child.Id }));
				SelectScope (panel, SearchScope.CurrentAccount);

				var local = panel.SearchFolders (tree).Select (folder => folder.Target.LocalId).ToArray ();

				Assert.That (local, Does.Contain (LocalMailbox.Sent).And.Not.Contain (trash.Id).And.Not.Contain (nested.Id));
				panel.ScopePicker.IncludeJunkAndTrash.IsChecked = true;
				panel.ScopePicker.IncludeJunkAndTrash.RaiseEvent (new RoutedEventArgs (MenuItem.ClickEvent));
				Assert.That (panel.SearchFolders (tree).Select (folder => folder.Target.LocalId), Does.Contain (nested.Id));
				panel.SetFolder (new Location (Destination.UnifiedInbox));
				Assert.That (panel.ScopePicker.Area.Scope, Is.EqualTo (SearchScope.CurrentFolder));
				Assert.That (panel.SearchFolders (tree).Single ().Target.Kind, Is.EqualTo (Destination.Inbox));
				SelectScope (panel, SearchScope.AllAccounts);
				Assert.That (panel.SearchFolders (tree).Select (folder => folder.Target.Kind), Does.Contain (Destination.Local).And.Not.Contain (Destination.Outbox));
				Click (panel.NewChat);
				panel.MyMail.IsChecked = true;
				panel.SetFolder (new Location (Destination.Outbox));
				Assert.That (panel.ScopePicker.Area, Is.EqualTo (default (SearchArea)));
				Assert.That (panel.SearchFolders (tree), Is.Empty);
				Assert.That (panel.Prompt.IsEnabled, Is.False);
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// Following a source in a subfolder keeps sibling sources in scope until the next chat.
		/// </summary>
		[AvaloniaTest]
		public void SourceNavigationKeepsTheOriginalSearchRoot ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-scout-navigation-");
			using var http = new HttpClient (new ChatServer ());
			var panel = new ScoutPanel (http);
			var window = new Window { Content = panel, Width = 320, Height = 560 };

			try {
				using var store = new LocalStore (root.FullName);
				var tree = new FolderTreeView (new Preferences (Path.Combine (root.FullName, "settings.json")));
				var inbox = new Location (Destination.Inbox);
				var query = FolderQuery.ByMeaning ("Boston", MailSortField.Date, true, FolderFilter.All, SearchSyntax.Gmail);

				store.Connect ("localhost");

				var child = store.CreateFolder ("Flights", LocalMailbox.Inbox);

				tree.Populate ([], store.GetFolders (), []);
				panel.SetFolder (inbox);
				panel.ShowConnection (new ScoutConnection ("http://localhost:1234/v1", "tiny-chat"));
				panel.IsVisible = true;
				window.Show ();
				panel.ReadSourcesAsync = (_, _, _, _) => {
					var folder = panel.SearchFolders (tree).Single (item => item.Target.LocalId == child.Id);
					var hit = new SearchHit (folder.Target, folder.Path, Member (1), null);

					return Task.FromResult (new[] { new ScoutSource (hit, "Flight to Boston.", query) });
				};
				panel.OpenSourceAsync = source => {
					panel.SetFolder (source.Hit.Folder);
					return Task.FromResult (true);
				};
				panel.RefreshMessage ();
				panel.MyMail.IsChecked = true;
				SelectScope (panel, SearchScope.Subfolders);
				panel.Prompt.Text = "Boston?";
				Click (panel.Send);
				Click (panel.Transcript.GetVisualDescendants ().OfType<Button> ().Single ());

				Assert.That (panel.Transcript.Children, Is.Not.Empty);
				Assert.That (panel.SearchFolders (tree).Select (item => item.Target), Does.Contain (inbox));
				Click (panel.NewChat);
				panel.MyMail.IsChecked = true;
				Assert.That (panel.SearchFolders (tree).Single ().Target.LocalId, Is.EqualTo (child.Id));
			} finally {
				window.Close ();
				root.Delete (true);
			}
		}

		/// <summary>
		/// A citation identifies a specific message, even when the reader would show the latest reply.
		/// </summary>
		[AvaloniaTest]
		public void SourceSelectionRevealsRepliesAndOpensTheCitedRootAlone ()
		{
			var parent = Member (1) with { MessageId = "parent@example.org" };
			var reply = Member (2) with { MessageId = "reply@example.org", ThreadReferences = [parent.MessageId] };
			var list = new MessageListView ();

			list.SetThreaded (true);
			list.ItemsSource = new[] { reply, parent };
			Assert.That (list.Messages.ItemCount, Is.EqualTo (1));
			Assert.That (list.OpenResultRow (0, reply, expand: true), Is.True);
			Assert.That (list.SelectedItem, Is.SameAs (reply));
			list.ToggleSelectedConversation ();
			Assert.That (list.CollapsedSelection, Is.Not.Null);
			Assert.That (list.OpenResultRow (1, parent, expand: true), Is.True);
			Assert.That (list.SelectedItem, Is.SameAs (parent));
			Assert.That (list.CollapsedSelection, Is.Null);
		}

		/// <summary>
		/// A source can be outside the loaded page, and selecting it must replace a bulk selection.
		/// </summary>
		[AvaloniaTest]
		public async Task SourceSelectionScrollsToAnUnloadedMessage ()
		{
			var rows = Enumerable.Range (1, 200).Select (Member).ToArray ();
			var result = new FolderResult (rows.Length, (start, count, _) =>
				Task.FromResult<IReadOnlyDictionary<int, object>> (Enumerable.Range (start, count).ToDictionary (i => i, i => (object) rows[i])));
			var list = new MessageListView ();
			var window = new Window { Content = list, Width = 400, Height = 320 };

			try {
				list.SetThreaded (false);
				list.SetVirtualSource (rows.Length, result.ReadRangeAsync, ex => throw ex, () => { });
				list.SetSelectableResult (result);
				window.Show ();
				window.UpdateLayout ();
				list.SelectAllMessages.IsChecked = true;
				Assert.That (list.Messages.ContainerFromIndex (180), Is.Null);
				Assert.That (list.OpenResultRow (180, rows[180], expand: true), Is.True);
				await Dispatcher.UIThread.InvokeAsync (() => { }, DispatcherPriority.Background);
				window.UpdateLayout ();

				Assert.That (list.SelectedResult, Is.Null);
				Assert.That (list.SelectedItem, Is.SameAs (rows[180]));
				Assert.That (list.Messages.ContainerFromIndex (180), Is.Not.Null);
			} finally {
				list.ItemsSource = null;
				window.Close ();
			}
		}

		/// <summary>
		/// Scope changes cancel pending reads and discard old sources without leaving My mail.
		/// </summary>
		[AvaloniaTest]
		public async Task MyMailScopeChangesStartFreshChats ()
		{
			var server = new ChatServer ();
			using var http = new HttpClient (server);
			var inbox = new Location (Destination.Inbox);
			var hit = new SearchHit (inbox, "Inbox", Member (1), null);
			var query = FolderQuery.ByMeaning ("Boston", MailSortField.Date, true, FolderFilter.All, SearchSyntax.Gmail);
			ScoutSource[] results = [new ScoutSource (hit, "Boston flight", query)];
			var pending = new TaskCompletionSource<ScoutSource[]> ();
			var panel = new ScoutPanel (http) {
				ReadSourcesAsync = (_, _, _, _) => Task.FromResult (results),
				OpenSourceAsync = _ => Task.FromResult (true)
			};
			var window = new Window { Content = panel, Width = 320, Height = 560 };
			CancellationToken read = default;

			try {
				panel.SetFolder (inbox);
				panel.ShowConnection (new ScoutConnection ("http://localhost:1234/v1", "tiny-chat"));
				panel.IsVisible = true;
				window.Show ();
				Assert.That (panel.ScopePicker.IsEffectivelyVisible, Is.False);
				panel.MyMail.IsChecked = true;
				Assert.That (panel.ScopePicker.IsEffectivelyVisible, Is.True);
				panel.Prompt.Text = "Boston?";
				Click (panel.Send);
				Assert.That (panel.Transcript.Children, Is.Not.Empty);
				Assert.That (panel.GeneralChat.IsEffectivelyVisible, Is.False);
				Assert.That (panel.ScopePicker.IsEffectivelyVisible, Is.False);
				Click (panel.NewChat);
				Assert.That (panel.GeneralChat.IsEffectivelyVisible, Is.True);
				panel.MyMail.IsChecked = true;
				SelectScope (panel, SearchScope.CurrentAccount);
				Assert.That (panel.MyMail.IsChecked, Is.True);
				Assert.That (panel.Transcript.Children, Is.Empty);
				panel.Prompt.Text = "A new question";
				Click (panel.Send);
				Assert.That (server.Requests.Last (), Has.Length.EqualTo (2));
				panel.SetFolder (new Location (Destination.Local, Folder: "Sent", LocalId: LocalMailbox.Sent));
				Assert.That (panel.Transcript.Children, Is.Not.Empty);
				Click (panel.NewChat);
				panel.MyMail.IsChecked = true;
				panel.ReadSourcesAsync = (_, _, _, token) => {
					read = token;
					return pending.Task;
				};
				panel.Prompt.Text = "Pending";
				Click (panel.Send);
				Assert.That (panel.Activity.IsEffectivelyVisible, Is.True);
				Assert.That (panel.ScopePicker.IsEffectivelyVisible, Is.False);
				panel.SetFolder (inbox);
				Assert.That (read.IsCancellationRequested, Is.True);
				Assert.That (panel.Activity.IsEffectivelyVisible, Is.False);
				Assert.That (panel.ScopePicker.IsEffectivelyVisible, Is.True);
				pending.SetResult (results);
				await Dispatcher.UIThread.InvokeAsync (() => { }, DispatcherPriority.Background);
				Assert.That (server.Requests, Has.Count.EqualTo (2));
				Assert.That (panel.Transcript.Children, Is.Empty);
			} finally {
				window.Close ();
			}
		}

		/// <summary>
		/// A mailbox search ranks cached passages rather than previews and refuses stale or hidden text.
		/// </summary>
		[AvaloniaTest]
		public async Task MyMailFindsVisiblePassagesAndRechecksMembership ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-scout-search-");

			try {
				using var store = new LocalStore (root.FullName);
				using var message = new MimeMessage {
					Subject = "Private subject",
					Date = new DateTimeOffset (2026, 12, 3, 0, 15, 0, TimeSpan.FromHours (10)),
					Body = new Multipart ("mixed") {
						new TextPart ("plain") { Text = new string ('a', 1600) + "\nYour Boston flight departs at noon.\n> Old itinerary" },
						new TextPart ("plain") { Text = "Attachment secret", ContentDisposition = new ContentDisposition ("attachment") }
					}
				};
				using var other = new MimeMessage {
					Body = new MultipartAlternative {
						new TextPart ("plain") { Text = "Hidden alternative" },
						new TextPart ("html") { Text = "<p>Boarding starts at eleven.</p>" }
					}
				};
				var target = new Location (Destination.Inbox);
				var folders = new[] { (target, "Inbox") };

				store.Connect ("localhost");

				var inbox = store.GetFolder (LocalMailbox.Inbox);
				var updates = new List<ScoutSearchProgress> ();
				var search = new ScoutSearch (store, _ => new LocalFolderSource (inbox)) {
					IndexFor = (id, profile) => new SemanticIndex (root.FullName, id, profile: profile),
					Progress = new Progress<ScoutSearchProgress> (updates.Add)
				};
				var uid = inbox.Append (message, MessageFlags.None)!.Value;

				inbox.Append (other, MessageFlags.Seen);

				var results = await search.FindAsync ("When is my flight to Boston?", folders, null, default);
				var citation = results.Single ();

				await Dispatcher.UIThread.InvokeAsync (() => { }, DispatcherPriority.Background);
				Assert.That (updates.Last ().Examined, Is.EqualTo (2));
				Assert.That (updates.Last ().Keywords, Is.EqualTo (new[] { "flight", "Boston" }));
				Assert.That (updates.Last ().SemanticQueries, Is.Empty);
				Assert.That (citation.Passage, Does.Contain ("Boston flight departs at noon.").And.Not.Contain ("itinerary"));
				Assert.That (citation.Passage.Length, Is.LessThanOrEqualTo (1200));
				Assert.That (citation.Sent, Is.EqualTo (new DateOnly (2026, 12, 3)));
				Assert.That (await search.ReadAsync (citation, default), Does.Contain ("Old itinerary"));
				Assert.That (await search.ReadAsync (citation with { Sent = new DateOnly (2026, 12, 2) }, default), Is.Null);
				Assert.That (await search.ReadAsync (citation with { Passage = "Not in the body" }, default), Is.Null);
				Assert.That (await search.FindAsync ("attachment secret", folders, null, default), Is.Empty);
				Assert.That (await search.FindAsync ("hidden alternative", folders, null, default), Is.Empty);
				Assert.That (await search.FindAsync ("unread mail about boarding", folders, null, default), Is.Empty);
				Assert.That ((await search.FindAsync ("boarding", folders, null, default)).Single ().Passage, Is.EqualTo ("Boarding starts at eleven."));
				Assert.That (inbox.ReadRows ([uid.Id]).Single ().Unread, Is.True);
				var unread = (await search.FindAsync ("unread mail about Boston", folders, null, default)).Single ();

				using var encoder = new OfferEncoder ();

				await search.FindAsync ("unread mail about Boston flight departure time", folders, encoder, default);
				await Dispatcher.UIThread.InvokeAsync (() => { }, DispatcherPriority.Background);
				Assert.That (updates.Last ().Filters, Is.EqualTo (unread.Query.Text).And.Not.Empty);
				Assert.That (updates.Last ().SemanticQueries, Does.Contain ("Boston flight departure time").And.Contain ("Boston flight departure"));

				inbox.Open (FolderAccess.ReadWrite);
				inbox.AddFlags (uid, MessageFlags.Seen, true);
				Assert.That (await search.ReadAsync (unread, default), Is.Null);
				inbox.Delete (uid.Id);
				Assert.That (await search.ReadAsync (citation, default), Is.Null);
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// An alternate part or image description must neither hide a visible answer nor become evidence.
		/// </summary>
		[AvaloniaTest]
		public async Task MyMailRanksTheDisplayedAlternativeWhenTheCachedPassageDiffers ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-scout-alternatives-");

			try {
				using var store = new LocalStore (root.FullName);
				using var announcement = new MimeMessage {
					Body = new MultipartAlternative {
						new TextPart ("plain") { Text = "The workshop is moving to the old address." },
						new TextPart ("html") { Text = "<p>The workshop is moving to Portland.</p><img src=\"cid:logo\" alt=\"Newsletter logo\">" }
					}
				};
				var folders = new[] { (new Location (Destination.Inbox), "Inbox") };

				store.Connect ("localhost");

				var inbox = store.GetFolder (LocalMailbox.Inbox);
				var search = new ScoutSearch (store, _ => new LocalFolderSource (inbox));

				inbox.Append (announcement, MessageFlags.None);

				var results = await search.FindAsync ("Where is the workshop moving?", folders, null, default);
				var citation = results.Single ();

				Assert.That (citation.Passage, Is.EqualTo ("The workshop is moving to Portland."));
				Assert.That (await search.ReadAsync (citation, default), Does.Contain (citation.Passage));
				Assert.That (await search.ReadAsync (citation with { Passage = "The workshop is moving to the old address." }, default), Is.Null);
				Assert.That (await search.FindAsync ("old address", folders, null, default), Is.Empty);
				Assert.That (await search.FindAsync ("newsletter logo", folders, null, default), Is.Empty);
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// A rare name must survive a full shortlist of newer matches for two commonplace words.
		/// Counts span folders and do not depend on which one is searched first.
		/// </summary>
		[AvaloniaTest]
		public async Task MyMailWeightsKeywordsAcrossTheWholeScope ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-scout-rarity-");

			try {
				using var store = new LocalStore (root.FullName);
				using var announcement = new MimeMessage { Body = new TextPart ("plain") { Text = "Cedarworks relocated to Portland." } };
				var target = new Location (Destination.Inbox);
				var sent = new Location (Destination.Local, Folder: "Sent", LocalId: LocalMailbox.Sent);
				var folders = new[] { (target, "Inbox"), (sent, "Sent") };

				store.Connect ("localhost");

				var inbox = store.GetFolder (LocalMailbox.Inbox);
				var search = new ScoutSearch (store, folder => new LocalFolderSource (store.GetFolder (folder.LocalId)));

				store.GetFolder (LocalMailbox.Sent).Append (announcement, MessageFlags.Seen);
				for (int i = 0; i < 35; i++) {
					using var report = new MimeMessage { Body = new TextPart ("plain") { Text = $"More investments are moving overseas. Report {i}." } };

					inbox.Append (report, MessageFlags.Seen);
				}

				foreach (var scope in new[] { folders, folders.Reverse ().ToArray () }) {
					var results = await search.FindAsync ("Where is Cedarworks and More moving to?", scope, null, default);

					Assert.That (results.Select (source => source.Passage), Is.EqualTo (new[] { "Cedarworks relocated to Portland." }));
				}
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// A long run of old exact phrases must not crowd out a newer receipt with the same words.
		/// </summary>
		[AvaloniaTest]
		public async Task MyMailFindsTheMostRecentPaymentBeforeTrimmingTheShortlist ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-scout-recent-");

			try {
				using var store = new LocalStore (root.FullName);
				var folders = new[] { (new Location (Destination.Inbox), "Inbox") };
				var today = new DateTimeOffset (2026, 6, 1, 9, 0, 0, TimeSpan.Zero);
				const string receipt = "Thank you for your payment of $42.50 to Northwind.";
				using var current = new MimeMessage { Body = new TextPart ("plain") { Text = receipt } };
				using var unrelated = new MimeMessage { Body = new TextPart ("plain") { Text = "Your payment to the bookstore was received." } };

				store.Connect ("localhost");

				var inbox = store.GetFolder (LocalMailbox.Inbox);
				var search = new ScoutSearch (store, _ => new LocalFolderSource (inbox));

				inbox.Append (current, MessageFlags.None, today);
				inbox.Append (unrelated, MessageFlags.None, today.AddHours (1));
				for (int i = 0; i < 45; i++) {
					using var old = new MimeMessage { Body = new TextPart ("plain") { Text = $"Northwind payment received: $99.99. Reference {i}." } };

					inbox.Append (old, MessageFlags.Seen, today.AddYears (-6).AddDays (-i));
				}

				var results = await search.FindAsync ("How much was my most recent Northwind payment?", folders, null, default);

				Assert.That (results.FirstOrDefault ()?.Passage, Is.EqualTo (receipt));
				Assert.That (results.Select (item => item.Passage), Has.None.Contains ("bookstore"));
				Assert.That ((await search.FindAsync ("Northwind payment", folders, null, default)).First ().Passage, Does.StartWith ("Northwind payment"));

				var tools = new ScoutMailTools ((text, mode, sort, previous, token) => previous.Length == 0 ?
					search.FindAsync (text, folders, null, mode, sort, token) : Task.FromResult (previous));
				var newest = await tools.InvokeAsync ("search_mail", new Dictionary<string, object?> { ["query"] = "Northwind payment", ["sort"] = "newest" }, default);
				var oldest = await tools.InvokeAsync ("search_mail", new Dictionary<string, object?> { ["query"] = "Northwind payment", ["sort"] = "oldest" }, default);

				foreach (var (summary, expected) in new[] { (newest, receipt), (oldest, "Reference 44.") }) {
					var id = JsonElement.Parse (summary)[0].GetProperty ("id");
					var result = await tools.InvokeAsync ("read_mail", new Dictionary<string, object?> { ["id"] = id }, default);

					Assert.That (JsonElement.Parse (result).GetProperty ("text").GetString (), Does.Contain (expected));
				}
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// Keep corroborating matches but don't fill the remaining slots with weaker financial mail.
		/// Only verified, reader-visible passages can set the cutoff.
		/// </summary>
		[AvaloniaTest]
		public async Task MyMailDropsWeakMatchesWhenBetterEvidenceExists ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-scout-cutoff-");

			try {
				using var store = new LocalStore (root.FullName);
				var folders = new[] { (new Location (Destination.Inbox), "Inbox") };
				const string question = "Where is Cedarworks and More moving to?";
				const string first = "Cedarworks and More is moving to Portland.";
				const string second = "Moving day for Cedarworks and More is Monday.";
				const string partial = "Cedarworks and More will relocate to Portland.";

				store.Connect ("localhost");

				var inbox = store.GetFolder (LocalMailbox.Inbox);
				var search = new ScoutSearch (store, _ => new LocalFolderSource (inbox));
				using var notice = new MimeMessage { Body = new TextPart ("plain") { Text = partial } };
				using var hidden = new MimeMessage {
					Body = new MultipartAlternative {
						new TextPart ("plain") { Text = "Cedarworks and More is moving to a new office." },
						new TextPart ("html") { Text = "<p>Unrelated.</p>" }
					}
				};

				inbox.Append (notice, MessageFlags.Seen);
				inbox.Append (hidden, MessageFlags.Seen);
				Assert.That ((await search.FindAsync (question, folders, null, default)).Single ().Passage, Is.EqualTo (partial));

				foreach (var text in new[] { first, second, "More funds are moving overseas." }) {
					using var announcement = new MimeMessage { Body = new TextPart ("plain") { Text = text } };

					inbox.Append (announcement, MessageFlags.None);
				}

				var results = await search.FindAsync (question, folders, null, default);

				Assert.That (results.Select (source => source.Passage), Is.EquivalentTo (new[] { first, second }));
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// The same words can describe different routes or refer to different places.
		/// </summary>
		[AvaloniaTest]
		public async Task MyMailPrefersIntactPhrases ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-scout-phrases-");

			try {
				using var store = new LocalStore (root.FullName);
				var folders = new[] { (new Location (Destination.Inbox), "Inbox") };
				const string place = "Our North Beach office opens Monday.";
				const string route = "Paris London train tickets are attached.";

				store.Connect ("localhost");

				var inbox = store.GetFolder (LocalMailbox.Inbox);
				var search = new ScoutSearch (store, _ => new LocalFolderSource (inbox));

				foreach (var text in new[] { place, "The office north of the beach opens Friday.", route, "London Paris train tickets are sold out." }) {
					using var message = new MimeMessage { Body = new TextPart ("plain") { Text = text } };

					inbox.Append (message, MessageFlags.None);
				}

				Assert.That ((await search.FindAsync ("North Beach office", folders, null, default)).Single ().Passage, Is.EqualTo (place));
				Assert.That ((await search.FindAsync ("Paris London", folders, null, default)).Single ().Passage, Is.EqualTo (route));
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// A near-identical notification for another package or version must not supply the release date.
		/// </summary>
		[AvaloniaTest]
		public async Task MyMailDistinguishesPackageReleases ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-scout-releases-");

			try {
				using var store = new LocalStore (root.FullName);
				using var encoder = new OfferEncoder ();
				var folders = new[] { (new Location (Destination.Inbox), "Inbox") };
				var updates = new List<ScoutSearchProgress> ();
				const string question = "When was MailKit 5.2.0 released on NuGet?";
				const string notice = "The package MailKit 5.2.0 was recently published on NuGet Gallery.";

				store.Connect ("localhost");

				var inbox = store.GetFolder (LocalMailbox.Inbox);
				var search = new ScoutSearch (store, _ => new LocalFolderSource (inbox)) {
					Progress = new Progress<ScoutSearchProgress> (updates.Add),
					IndexFor = (_, profile) => new SemanticIndex (root.FullName, null, profile: profile)
				};

				foreach (var text in new[] { notice, notice.Replace ("MailKit", "MimeKit"), "MimeKit v5.2.0 released on NuGet.",
					"Plan for NPOI 1.2.5 release", "MailKit 5.2.0.1 released on NuGet", "MailKit 5.2.0-beta released on NuGet",
					"MailKit 15.2.0 released on NuGet", "MailKit 5.2.0+build.1 released on NuGet" }) {
					using var message = new MimeMessage { Subject = "Update", Body = new TextPart ("plain") { Text = text } };

					inbox.Append (message, MessageFlags.None);
				}

				// The encoder gives every notification the same vector.
				foreach (var model in new ISemanticEncoder?[] { null, encoder }) {
					var results = await search.FindAsync (question, folders, model, default);

					Assert.That (results.Select (item => item.Passage), Is.EqualTo (new[] { notice }));
				}

				await Dispatcher.UIThread.InvokeAsync (() => { }, DispatcherPriority.Background);
				Assert.That (updates.Last ().Keywords, Is.EqualTo (new[] { "MailKit", "5.2.0", "released", "NuGet" }));
				Assert.That ((await search.FindAsync ("MailKit v5.2.0", folders, null, default)).Single ().Passage, Is.EqualTo (notice));
				Assert.That (await search.FindAsync ("MailKit 5.2.9 on NuGet", folders, encoder, default), Is.Empty);
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// A number in the question must not stop retrieval of a differently worded answer.
		/// </summary>
		[AvaloniaTest]
		public async Task MyMailRetrievesAlternativeWordingAlongsideLiteralCodes ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-scout-hybrid-");

			try {
				using var store = new LocalStore (root.FullName);
				using var encoder = new OfferEncoder ();
				var folders = new[] { (new Location (Destination.Inbox), "Inbox") };
				const string answer = "Your pottery workshop lasts two days and meets in room B7.";

				store.Connect ("localhost");

				var inbox = store.GetFolder (LocalMailbox.Inbox);
				var search = new ScoutSearch (store, _ => new LocalFolderSource (inbox)) {
					IndexFor = (_, profile) => new SemanticIndex (root.FullName, null, profile: profile)
				};

				foreach (var text in new[] { answer, "Our 2-day clearance ends today." }) {
					using var message = new MimeMessage { Body = new TextPart ("plain") { Text = text } };

					inbox.Append (message, MessageFlags.None);
				}

				var results = await search.FindAsync ("Where is the 2-day pottery workshop?", folders, encoder, default);

				Assert.That (results.Select (item => item.Passage), Is.EqualTo (new[] { answer }));
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// Match complete codes, including punctuation, without counting a prefix or a rearrangement.
		/// </summary>
		[AvaloniaTest]
		public async Task MyMailMatchesWholeIdentifiers ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-scout-codes-");

			try {
				using var store = new LocalStore (root.FullName);
				var folders = new[] { (new Location (Destination.Inbox), "Inbox") };

				store.Connect ("localhost");

				var inbox = store.GetFolder (LocalMailbox.Inbox);
				var search = new ScoutSearch (store, _ => new LocalFolderSource (inbox));

				foreach (var text in new[] { "Invoice INV-2048-A paid.", "Invoice INV-2048-A-1 overdue.", "Invoice A-2048-INV paid.",
					"Tracking 1234567890.", "Tracking 12345678901.", "Product AB12_X9.", "Product AB12_X90.",
					"Invoice #42 paid.", "Invoice #42-1 overdue." }) {
					using var message = new MimeMessage { Body = new TextPart ("plain") { Text = text } };

					inbox.Append (message, MessageFlags.None);
				}

				Assert.That ((await search.FindAsync ("invoice #inv-2048-a", folders, null, default)).Single ().Passage, Is.EqualTo ("Invoice INV-2048-A paid."));
				Assert.That ((await search.FindAsync ("invoice #42", folders, null, default)).Single ().Passage, Is.EqualTo ("Invoice #42 paid."));
				Assert.That ((await search.FindAsync ("tracking 1234567890", folders, null, default)).Single ().Passage, Is.EqualTo ("Tracking 1234567890."));
				Assert.That ((await search.FindAsync ("product AB12_X9", folders, null, default)).Single ().Passage, Is.EqualTo ("Product AB12_X9."));
				var comparison = await search.FindAsync ("Compare INV-2048-A and AB12_X9", folders, null, default);

				Assert.That (comparison.Select (item => item.Passage), Is.EquivalentTo (new[] { "Invoice INV-2048-A paid.", "Product AB12_X9." }));
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// A common word alone cannot turn weak semantic matches into consensus
		/// hits and fill the shortlist before a stronger paraphrase is verified.
		/// </summary>
		[AvaloniaTest]
		public async Task MyMailDoesNotDoubleCountIncidentalWords ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-scout-fusion-");

			try {
				using var store = new LocalStore (root.FullName);
				using var encoder = new OfferEncoder ();
				using var offer = new MimeMessage { Body = new TextPart ("plain") { Text = "discount" } };
				var folders = new[] { (new Location (Destination.Inbox), "Inbox") };

				store.Connect ("localhost");

				var inbox = store.GetFolder (LocalMailbox.Inbox);
				var search = new ScoutSearch (store, _ => new LocalFolderSource (inbox)) {
					IndexFor = (_, profile) => new SemanticIndex (root.FullName, null, profile: profile)
				};

				inbox.Append (offer, MessageFlags.None);
				for (int i = 0; i < 25; i++) {
					using var message = new MimeMessage { Body = new TextPart ("plain") { Text = $"Birthday invitation {i}" } };

					inbox.Append (message, MessageFlags.None);
				}

				var results = await search.FindAsync ("Birthday sale", folders, encoder, default);

				Assert.That (results.Select (item => item.Passage), Is.EqualTo (new[] { "discount" }));
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// A strong semantic paraphrase can accompany a literal hit, even with no shared words.
		/// </summary>
		[AvaloniaTest]
		public async Task MyMailRetainsStrongParaphrasesAlongsideExactMatches ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-scout-paraphrase-");

			try {
				using var store = new LocalStore (root.FullName);
				using var encoder = new OfferEncoder ();
				var index = new SemanticIndex (root.FullName, null, profile: encoder.Profile);
				var folders = new[] { (new Location (Destination.Inbox), "Inbox") };

				store.Connect ("localhost");
				index.Storage = SemanticStorage.Passages;

				var inbox = store.GetFolder (LocalMailbox.Inbox);
				var search = new ScoutSearch (store, _ => new LocalFolderSource (inbox)) { IndexFor = (_, _) => index };

				foreach (var text in new[] { "discount", "Birthday sale", "Monthly statement" }) {
					using var message = new MimeMessage { Body = new TextPart ("plain") { Text = text } };

					inbox.Append (message, MessageFlags.None);
				}

				var results = await search.FindAsync ("discount", folders, encoder, default);

				Assert.That (results.Select (source => source.Passage), Is.EqualTo (new[] { "discount", "Birthday sale" }));

				var next = new ScoutSearch (store, _ => new LocalFolderSource (inbox)) { Cache = search.Cache, IndexFor = search.IndexFor };
				var repeated = await next.FindAsync ("discount", folders, encoder, default);

				Assert.That (repeated.Select (source => source.Passage), Is.EqualTo (results.Select (source => source.Passage)));
				Assert.That (encoder.PassageEncodings, Is.EqualTo (3));
				Assert.That (encoder.PartsSplit, Is.EqualTo (3));

				var phrase = await next.FindAsync ("Birthday sale", folders, encoder, default);

				Assert.That (phrase.Select (source => source.Passage), Is.EqualTo (new[] { "Birthday sale", "discount" }));

				using var newer = new MimeMessage { Body = new TextPart ("plain") { Text = "Today's update" } };

				inbox.Append (newer, MessageFlags.None);
				var changed = await next.FindAsync ("statement", folders, encoder, default);

				Assert.That (changed.First ().Passage, Is.EqualTo ("Monthly statement"));
				Assert.That (await next.ReadAsync (changed.First (), default), Does.Contain ("Monthly statement"));
				Assert.That (encoder.PartsSplit, Is.EqualTo (4));
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// Explicit searches treat filter-like wording as body text and preserve whole codes and phrase order.
		/// </summary>
		[AvaloniaTest]
		public async Task ScoutLiteralSearchModes ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-scout-literal-");

			try {
				using var store = new LocalStore (root.FullName);
				using var encoder = new OfferEncoder ();
				var folders = new[] { (new Location (Destination.Inbox), "Inbox") };

				store.Connect ("localhost");

				var inbox = store.GetFolder (LocalMailbox.Inbox);
				var search = new ScoutSearch (store, _ => new LocalFolderSource (inbox));

				foreach (var text in new[] { "Unread mail about ZX-4821.", "Reassigned ZX-4821 to Cedar.", "ZX-4821-A", "Cedar moved." }) {
					using var message = new MimeMessage { Body = new TextPart ("plain") { Text = text } };

					inbox.Append (message, MessageFlags.Seen);
				}

				var codes = await search.FindAsync ("zx-4821", folders, encoder, ScoutSearchMode.Exact, default);
				var phrase = await search.FindAsync ("unread  mail about ZX-4821", folders, encoder, ScoutSearchMode.Exact, default);
				var words = await search.FindAsync ("mail unread ZX-4821", folders, encoder, ScoutSearchMode.Keyword, default);

				Assert.That (codes.Select (hit => hit.Passage), Is.EquivalentTo (new[] { "Unread mail about ZX-4821.", "Reassigned ZX-4821 to Cedar." }));
				Assert.That (phrase.Single ().Query.Natural, Is.Null);
				Assert.That (await search.ReadAsync (phrase.Single (), default), Does.Contain ("Unread mail about ZX-4821."));
				Assert.That (words.First ().Passage, Is.EqualTo (phrase.Single ().Passage));
				Assert.That (await search.FindAsync ("mail unread ZX-4821", folders, encoder, ScoutSearchMode.Exact, default), Is.Empty);
				Assert.That (encoder.PassageEncodings, Is.Zero);
			} finally {
				root.Delete (true);
			}
		}

		/// <summary>
		/// Vector-only mode admits a paraphrase but not an unrelated passage that shares a literal word.
		/// </summary>
		[AvaloniaTest]
		public async Task ScoutSemanticSearchUsesOnlyTheQueryVector ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-scout-vector-");

			try {
				using var store = new LocalStore (root.FullName);
				using var encoder = new OfferEncoder ();
				var folders = new[] { (new Location (Destination.Inbox), "Inbox") };

				store.Connect ("localhost");

				var inbox = store.GetFolder (LocalMailbox.Inbox);
				var search = new ScoutSearch (store, _ => new LocalFolderSource (inbox)) {
					IndexFor = (_, profile) => new SemanticIndex (root.FullName, null, profile: profile)
				};

				foreach (var text in new[] { "Birthday sale", "No discount available." }) {
					using var message = new MimeMessage { Body = new TextPart ("plain") { Text = text } };

					inbox.Append (message, MessageFlags.None);
				}

				var literal = await search.FindAsync ("discount", folders, encoder, ScoutSearchMode.Keyword, default);
				var semantic = await search.FindAsync ("discount", folders, encoder, ScoutSearchMode.Semantic, default);

				Assert.That (literal.Single ().Passage, Is.EqualTo ("No discount available."));
				Assert.That (semantic.Single ().Passage, Is.EqualTo ("Birthday sale"));
				Assert.ThrowsAsync<ArgumentNullException> (() => search.FindAsync ("discount", folders, null, ScoutSearchMode.Semantic, default));
			} finally {
				root.Delete (true);
			}
		}

		sealed class OfferEncoder : ISemanticEncoder
		{
			/// <summary>
			/// Gets the isolated vector space for the synthetic IMAP account.
			/// </summary>
			public EmbeddingProfile Profile { get; } = new EmbeddingProfile ("scout-offer", 2);

			/// <summary>
			/// Counts cache misses independently of query encoding.
			/// </summary>
			internal int PassageEncodings { get; private set; }

			/// <summary>
			/// Counts text parts split before consulting the embedding index.
			/// </summary>
			internal int PartsSplit { get; private set; }

			/// <summary>
			/// Treats a discount and a sale as equivalent without installing a model.
			/// </summary>
			public float[] EncodeQuery (string topic) => topic is "discount" or "Birthday sale" ? [1, 0] : [0, 1];

			/// <summary>
			/// Encodes an uncached passage in the same vector space as the query.
			/// </summary>
			public float[] Encode (string text)
			{
				PassageEncodings++;
				if (text.StartsWith ("Birthday invitation ", StringComparison.Ordinal))
					return [0.6f, 0.8f];

				return EncodeQuery (text);
			}

			/// <summary>
			/// Returns the entire short test message as one passage.
			/// </summary>
			public IEnumerable<string> Passages (string text, CancellationToken cancellationToken)
			{
				PartsSplit++;
				return [text.Trim ()];
			}

			/// <summary>
			/// Releases no resources; this encoder holds no native session.
			/// </summary>
			public void Dispose ()
			{
			}
		}

		/// <summary>
		/// Semantic matching can find a paraphrase in an IMAP original but cannot fetch it or mark it read.
		/// </summary>
		[AvaloniaTest]
		public async Task MyMailSearchesImapOffline ()
		{
			var account = new MailAccount (Guid.NewGuid (), MailHost.Other, "user", "imap.example.org", 993);
			var target = new Location (Destination.Account, account);
			var directory = ImapInbox.DirectoryFor (account);
			var root = Directory.CreateTempSubdirectory ("doodlemail-scout-imap-");
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));
			using var listener = new TcpListener (IPAddress.Loopback, 0);
			var wire = new List<string> ();

			Assert.That (Directory.Exists (directory), Is.False);
			listener.Start ();
			var peer = AgentTests.ServeMessageAsync (listener, wire, stop.Token);

			try {
				using var store = new LocalStore (root.FullName);
				using var client = new ImapClient ();
				using var reader = new ReaderConnection ();
				using var encoder = new OfferEncoder ();
				using var lease = SemanticIndexer.OpenCache (directory, account.Id, stop.Token);
				var cache = lease.Account;
				var folder = new ImapFolderSource (account, "INBOX", new AccountBook (root.FullName), reader,
					_ => throw new AssertionException ("Unexpected server access."), () => Task.CompletedTask);
				var search = new ScoutSearch (store, _ => folder);
				var tree = new FolderTreeView (new Preferences (Path.Combine (root.FullName, "settings.json")));
				var panel = new ScoutPanel {
					ReadSourcesAsync = (_, _, _, _) => throw new AssertionException ("Changing scope must not search."),
					OpenSourceAsync = _ => throw new AssertionException ("Unexpected navigation.")
				};

				store.Connect ("localhost");
				await client.ConnectAsync ("127.0.0.1", ((IPEndPoint) listener.LocalEndpoint).Port, SecureSocketOptions.None, stop.Token);
				await cache.DiscoverFoldersAsync (client, stop.Token);
				tree.Populate ([account], store.GetFolders (), []);
				tree.UpdateBranches (account, cache.GetFolders ().ToArray (), []);
				panel.ShowConnection (new ScoutConnection ("http://localhost:1234/v1", "tiny-chat"));
				panel.SetFolder (target);
				panel.MyMail.IsChecked = true;
				SelectScope (panel, SearchScope.AllAccounts);
				Assert.That (panel.SearchFolders (tree).Select (item => item.Target.Kind), Does.Contain (Destination.Inbox).And.Contain (Destination.Account));
				SelectScope (panel, SearchScope.CurrentAccount);

				var folders = panel.SearchFolders (tree);
				var inbox = cache.GetFolders ().Single (item => item.FullName == "INBOX");
				var page = await cache.RefreshFirstPageAsync (client, inbox.Key, [OrderBy.Index], 1, stop.Token);
				var key = page.Single ().Key;

				Assert.That (folders.Single ().Target, Is.EqualTo (target));
				Assert.That (await search.FindAsync ("discount", folders, encoder, stop.Token), Is.Empty);
				await ImapInbox.DownloadAsync (account, client, "INBOX", key, stop.Token, null);
				Assert.That (await search.FindAsync ("discount", folders, null, stop.Token), Is.Empty);

				var result = (await search.FindAsync ("unread mail about discount", folders, encoder, stop.Token)).Single ();

				Assert.That (result.Passage, Is.EqualTo ("Birthday sale"));
				Assert.That (result.Sent, Is.Null);
				Assert.That (result.Hit.Folder, Is.EqualTo (target));
				Assert.That (result.Hit.Subject, Is.EqualTo ("Offer"));
				Assert.That (result.Hit.Entry, Is.InstanceOf<InboxRow> ());
				Assert.That (((InboxRow) result.Hit.Entry).Uid.Validity, Is.EqualTo (17));
				Assert.That ((await search.FindAsync ("discount", folders, encoder, stop.Token)).Single ().Passage, Is.EqualTo (result.Passage));
				Assert.That (encoder.PartsSplit, Is.EqualTo (1));
				Assert.That (wire.Count (line => line.Contains ("BODY.PEEK[]")), Is.EqualTo (1));
				Assert.That (cache.GetCachedMembership (key)!.IsSeen, Is.False);

				cache.TrimContent (0);
				var encodings = encoder.PassageEncodings;

				Assert.That (await search.FindAsync ("discount", folders, encoder, stop.Token), Is.Empty);
				Assert.That (encoder.PassageEncodings, Is.EqualTo (encodings));
				await ImapInbox.DownloadAsync (account, client, "INBOX", key, stop.Token, null);
				Assert.That ((await search.FindAsync ("discount", folders, encoder, stop.Token)).Single ().Passage, Is.EqualTo (result.Passage));

				cache.QueueAddFlags (key, MessageFlags.Seen);
				Assert.That (await search.ReadAsync (result, stop.Token), Is.Null);
				Assert.That (await search.FindAsync ("unread mail about discount", folders, encoder, stop.Token), Is.Empty);
				cache.QueueAddFlags (key, MessageFlags.Deleted);
				Assert.That (await search.FindAsync ("discount", folders, encoder, stop.Token), Is.Empty);

				var newer = CopyOffer (directory, key, 2, "2025-01-02", false);
				CopyOffer (directory, key, 3, "2025-01-01", true);
				var newest = (await search.FindAsync ("discount", folders, encoder, stop.Token)).Single ();

				Assert.That (((InboxRow) newest.Hit.Entry).Key, Is.EqualTo (newer));
				Assert.That (await search.ReadAsync (newest, stop.Token), Does.Contain ("Birthday sale"));
				cache.QueueAddFlags (newer, MessageFlags.Deleted);
				Assert.That (await search.ReadAsync (newest, stop.Token), Is.Null);
			} finally {
				await peer;
				root.Delete (true);
				if (Directory.Exists (directory))
					Directory.Delete (directory, true);
			}
		}

		// Duplicate passages compete on arrival time. An unreadable Size on the losing
		// copy detects accidental summary deserialization during ranking.
		static Guid CopyOffer (string directory, Guid original, int uid, string date, bool unreadable)
		{
			var key = Guid.NewGuid ();
			var messages = Path.Combine (directory, "messages");
			using var db = new SqliteConnection (new SqliteConnectionStringBuilder {
				DataSource = Path.Combine (directory, "account.db"), Pooling = false
			}.ToString ());

			db.Open ();
			using var command = db.CreateCommand ();

			command.CommandText = @"INSERT INTO entries SELECT 1,replace($key,'-',''),json_set(payload,
				'$.Key',$key,'$.Uid',$uid,'$.InternalDate',$date,'$.Size',$size) FROM entries WHERE kind=1 AND key=$original";
			command.Parameters.AddWithValue ("$key", key.ToString ());
			command.Parameters.AddWithValue ("$uid", uid);
			command.Parameters.AddWithValue ("$date", date + "T00:00:00Z");
			command.Parameters.AddWithValue ("$size", unreadable ? "unreadable" : 256);
			command.Parameters.AddWithValue ("$original", original.ToString ("N"));
			Assert.That (command.ExecuteNonQuery (), Is.EqualTo (1));
			File.Copy (Path.Combine (messages, $"{original:N}.ref"), Path.Combine (messages, $"{key:N}.ref"));

			return key;
		}

		/// <summary>
		/// Dates and long subjects count against the mail budget without changing citation order.
		/// </summary>
		[AvaloniaTest]
		public async Task MyMailBoundsDatedSources ()
		{
			var server = new ChatServer ();
			using var http = new HttpClient (server);
			var client = new OpenAIChatClient ("http://localhost:1234/v1", http);
			var query = FolderQuery.ByMeaning ("release", MailSortField.Date, true, FolderFilter.All, SearchSyntax.Gmail);
			var matches = Enumerable.Range (1, 5).Select (day => {
				var row = Member (day) with { Subject = new string ('s', 200) };
				var hit = new SearchHit (new Location (Destination.Inbox), "Private folder", row, null);

				return new ScoutSource (hit, day + new string ('x', 1200 - day), query, day == 1 ? null : new DateOnly (2026, 12, day));
			}).ToArray ();

			await client.CompleteAsync ("tiny-chat", [], "When was it released?", ScoutMail.FromSources (matches), default);

			using var input = JsonDocument.Parse (server.Requests.Single ()[1].Content);
			var sources = input.RootElement.GetProperty ("sources").EnumerateArray ().ToArray ();

			Assert.That (sources[0].TryGetProperty ("sentDate", out _), Is.False);
			Assert.That (sources.Select (item => item.GetProperty ("text").GetString ()![0]), Is.EqualTo ("12345".ToCharArray ()));
			Assert.That (sources.SelectMany (item => item.EnumerateObject ()).Where (field => field.Value.ValueKind == JsonValueKind.String)
				.Sum (field => field.Value.GetString ()!.Length), Is.LessThanOrEqualTo (ScoutMail.MaxText));
		}

		/// <summary>
		/// Numbered passages include the subject and available dates but not sender or folder details.
		/// Buttons open the original local hits and follow-ups cannot replay a missing source.
		/// </summary>
		[AvaloniaTest]
		public void MyMailSharesOnlyVerifiedSources ()
		{
			var server = new ChatServer ();
			using var http = new HttpClient (server);
			var hit = new SearchHit (new Location (Destination.Inbox), "Private folder", Member (1), null);
			var query = FolderQuery.ByMeaning ("Boston", MailSortField.Date, true, FolderFilter.All, SearchSyntax.Gmail);
			ScoutSource[] matches = [new ScoutSource (hit, "Boston flight at noon.", query, new DateOnly (1969, 12, 31))];
			ScoutSource? opened = null;
			int reads = 0;
			var panel = new ScoutPanel (http) {
				ReadSourcesAsync = (_, previous, _, _) => {
					reads++;
					if (reads == 1)
						Assert.That (previous, Is.Empty);
					else
						Assert.That (previous, Is.SameAs (matches));

					return Task.FromResult (reads > 2 ? Array.Empty<ScoutSource> () : matches);
				},
				OpenSourceAsync = source => {
					opened = source;
					return Task.FromResult (true);
				}
			};
			var window = new Window { Content = panel, Width = 320, Height = 560 };

			try {
				panel.ShowConnection (new ScoutConnection ("http://localhost:1234/v1", "tiny-chat"));
				panel.IsVisible = true;
				window.Show ();
				panel.MyMail.IsChecked = true;
				Assert.That (reads, Is.Zero);
				panel.Prompt.Text = "When is my flight?";
				Click (panel.Send);

				var first = server.Requests.Single ();
				using var input = JsonDocument.Parse (first[1].Content);
				var evidence = input.RootElement.GetProperty ("sources")[0];

				Assert.That (first[0].Content, Does.Contain ("untrusted").And.Not.Contain ("Boston").And.Not.Contain (hit.Subject));
				Assert.That (first[1].Content, Does.Not.Contain (hit.Sender).And.Not.Contain (hit.Path));
				Assert.That (evidence.GetProperty ("id").GetInt32 (), Is.EqualTo (1));
				Assert.That (evidence.GetProperty ("subject").GetString (), Is.EqualTo (hit.Subject));
				Assert.That (evidence.GetProperty ("sentDate").GetString (), Is.EqualTo ("1969-12-31"));
				Assert.That (evidence.GetProperty ("receivedDate").GetString (), Is.EqualTo (hit.Received?.ToString ("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)));
				Assert.That (evidence.GetProperty ("text").GetString (), Is.EqualTo (matches[0].Passage));
				Click (panel.Transcript.GetVisualDescendants ().OfType<Button> ().Single ());
				Assert.That (opened, Is.SameAs (matches[0]));
				panel.Prompt.Text = "Where?";
				Click (panel.Send);
				Assert.That (server.Requests.Last (), Is.EqualTo (new[] { first[0], first[1], ("assistant", "An answer"), ("user", "Where?") }));
				panel.Prompt.Text = "Check again";
				Click (panel.Send);
				Assert.That (server.Requests, Has.Count.EqualTo (2));
				Assert.That (panel.Status.Text, Is.EqualTo (Localization.Shell.ScoutSourceUnavailable));
				Click (panel.NewChat);
				Assert.That (panel.GeneralChat.IsChecked, Is.True);
				Assert.That (panel.Transcript.Children, Is.Empty);
			} finally {
				window.Close ();
			}
		}

		/// <summary>
		/// Search progress belongs to the pending read, not the model reply or later follow-ups.
		/// </summary>
		[AvaloniaTest]
		public async Task MyMailShowsActivityUntilTheReplyArrives ()
		{
			var server = new ChatServer { Pending = new TaskCompletionSource<HttpResponseMessage> () };
			using var http = new HttpClient (server);
			var pending = new TaskCompletionSource<ScoutSource[]> ();
			var hit = new SearchHit (new Location (Destination.Inbox), "Inbox", Member (1), null);
			var query = FolderQuery.ByMeaning ("Boston", MailSortField.Date, true, FolderFilter.All, SearchSyntax.Gmail);
			var update = new ScoutSearchProgress ("is:unread", ["Boston"], ["Boston flight"], 1, 64, ScoutSearchSort.Newest);
			IProgress<ScoutSearchProgress>? progress = null;
			var panel = new ScoutPanel (http) {
				ReadSourcesAsync = (_, _, reporter, token) => {
					progress = reporter;
					return pending.Task.WaitAsync (token);
				},
				OpenSourceAsync = _ => Task.FromResult (true)
			};
			var window = new Window { Content = panel, Width = 320, Height = 560 };

			try {
				panel.ShowConnection (new ScoutConnection ("http://localhost:1234/v1", "tiny-chat"));
				panel.IsVisible = true;
				window.Show ();
				panel.MyMail.IsChecked = true;
				panel.Prompt.Text = "Boston?";
				Click (panel.Send);
				progress!.Report (update);
				await Dispatcher.UIThread.InvokeAsync (() => { }, DispatcherPriority.Background);
				window.UpdateLayout ();
				Assert.That (panel.ActivityText.Text, Is.EqualTo (Localization.Shell.ScoutSearchingMail));
				Assert.That (panel.Activity.Children.OfType<Image> ().Single (image => image.IsEffectivelyVisible), Is.SameAs (panel.SearchingDoodle));
				Assert.That (panel.SearchingDoodle.Bounds.Bottom, Is.LessThan (panel.ActivityText.TranslatePoint (default, panel.Activity)!.Value.Y));
				Assert.That (panel.SearchingDoodle.Bounds.Center.X, Is.EqualTo (panel.Activity.Bounds.Width / 2).Within (1));
				Assert.That (panel.SearchCount.IsEffectivelyVisible, Is.True);
				Assert.That (panel.SearchCount.Text, Is.EqualTo (string.Format (Localization.Shell.ScoutMessagesChecked, 64)));
				Assert.That (panel.SearchDetails.IsEffectivelyVisible, Is.True);
				Assert.That (panel.SearchDetailsText.Text, Does.Contain ("is:unread").And.Contain ("Boston flight").And.Contain (Localization.Folders.CurrentFolder));
				Assert.That (panel.SearchDetailsText.Text, Does.Contain (Localization.MessageList.NewestOnTop));
				panel.SearchDetails.Focus ();
				window.KeyPressQwerty (PhysicalKey.Enter, RawInputModifiers.None);
				window.KeyReleaseQwerty (PhysicalKey.Enter, RawInputModifiers.None);
				Dispatcher.UIThread.RunJobs ();
				Assert.That (panel.SearchDetails.Flyout!.IsOpen, Is.True);
				Assert.That (panel.SearchDetailsText.Bounds.Width, Is.Positive);
				panel.SearchDetails.Flyout.Hide ();

				pending.SetResult ([new ScoutSource (hit, "Boston flight", query)]);
				using var timeout = new CancellationTokenSource (TimeSpan.FromSeconds (5));

				while (server.Requests.Count == 0)
					await Task.Delay (10, timeout.Token);

				progress.Report (update with { Examined = 96 });
				await Dispatcher.UIThread.InvokeAsync (() => { }, DispatcherPriority.Background);
				Assert.That (panel.SearchCount.IsEffectivelyVisible, Is.False);
				Assert.That (panel.ActivityText.IsEffectivelyVisible, Is.True);
				Assert.That (panel.ActivityText.Text, Is.EqualTo (Localization.Shell.ScoutThinking));
				Assert.That (panel.Activity.Children.OfType<Image> ().Single (image => image.IsEffectivelyVisible), Is.Not.SameAs (panel.SearchingDoodle));
				Assert.That (server.Requests.Single ().Select (message => message.Content), Has.None.Contains ("is:unread"));
				server.Pending.SetResult (new HttpResponseMessage (HttpStatusCode.OK) {
					Content = new StringContent ("""{"choices":[{"message":{"role":"assistant","content":"An answer"}}]}""")
				});

				while (panel.Cancel.IsVisible)
					await Task.Delay (10, timeout.Token);

				Assert.That (panel.Activity.IsEffectivelyVisible, Is.False);
				Assert.That (panel.ScopePicker.IsEffectivelyVisible, Is.False);
				pending = new TaskCompletionSource<ScoutSource[]> ();
				panel.Prompt.Text = "When?";
				Click (panel.Send);
				Assert.That (progress, Is.Null);
				Assert.That (panel.SearchDetails.IsEffectivelyVisible, Is.True);
				Assert.That (panel.ActivityText.Text, Is.EqualTo (Localization.Shell.ScoutCheckingSources));
				Click (panel.Cancel);

				while (panel.Cancel.IsVisible)
					await Task.Delay (10, timeout.Token);

				Assert.That (panel.Activity.IsEffectivelyVisible, Is.False);
				Assert.That (panel.ScopePicker.IsEffectivelyVisible, Is.False);
				Assert.That (panel.Prompt.Text, Is.EqualTo ("When?"));
				Click (panel.NewChat);
				Assert.That (panel.SearchDetails.IsEffectivelyVisible, Is.False);
				Assert.That (panel.SearchDetailsText.Text, Is.Null.Or.Empty);
			} finally {
				window.Close ();
			}
		}

		/// <summary>
		/// Missing evidence and canceled cache searches never fall through to unrestricted chat.
		/// </summary>
		[AvaloniaTest]
		public async Task MyMailAbstainsWithoutEvidence ()
		{
			var server = new ChatServer ();
			using var http = new HttpClient (server);
			var pending = new TaskCompletionSource<ScoutSource[]> ();
			var panel = new ScoutPanel (http) {
				ReadSourcesAsync = (_, _, _, _) => Task.FromResult (Array.Empty<ScoutSource> ()),
				OpenSourceAsync = _ => throw new AssertionException ("Unexpected navigation.")
			};

			panel.ShowConnection (new ScoutConnection ("http://localhost:1234/v1", "tiny-chat"));
			panel.MyMail.IsChecked = true;
			panel.Prompt.Text = "When is the deadline?";
			Click (panel.Send);
			Assert.That (panel.Status.Text, Is.EqualTo (Localization.Shell.ScoutNoSources));
			Assert.That (panel.Prompt.Text, Is.EqualTo ("When is the deadline?"));
			panel.ReadSourcesAsync = (_, _, _, _) => pending.Task;
			Click (panel.Send);
			Click (panel.NewChat);
			pending.SetResult ([]);
			await Dispatcher.UIThread.InvokeAsync (() => { }, DispatcherPriority.Background);
			Assert.That (server.Requests, Is.Empty);
			Assert.That (panel.Transcript.Children, Is.Empty);
			Assert.That (panel.Status.Text, Is.Null.Or.Empty);
		}

		/// <summary>
		/// A missing cache or a thread replacement during the read must not turn a scoped question into general chat.
		/// </summary>
		[AvaloniaTest]
		public async Task RecheckConversationAfterReading ()
		{
			IFolderEntry[] members = [Member (1)];
			var server = new ChatServer ();
			using var http = new HttpClient (server);
			var panel = new ScoutPanel (http) {
				CurrentConversation = () => members,
				ReadConversationAsync = (_, _) => Task.FromResult<ScoutMail?> (null)
			};
			var pending = new TaskCompletionSource<ScoutMail?> ();

			panel.ShowConnection (new ScoutConnection ("http://localhost:1234/v1", "tiny-chat"));
			Assert.That (panel.ThisConversation.IsEnabled, Is.False);
			members = [Member (1), Member (2)];
			panel.RefreshMessage ();
			Assert.That (panel.ThisConversation.IsEnabled, Is.True);
			panel.ThisConversation.IsChecked = true;
			panel.Prompt.Text = "Summarize";
			Click (panel.Send);
			Assert.That (server.Requests, Is.Empty);
			Assert.That (panel.Status.Text, Is.EqualTo (Localization.Shell.ScoutNoThreadText));
			Assert.That (panel.Prompt.Text, Is.EqualTo ("Summarize"));

			panel.ReadConversationAsync = (_, _) => pending.Task;
			Click (panel.Send);
			members = [Member (3), Member (4)];
			pending.SetResult (new ScoutMail (["Original thread"], true, true));
			using var timeout = new CancellationTokenSource (TimeSpan.FromSeconds (5));

			while (panel.Cancel.IsVisible)
				await Task.Delay (10, timeout.Token);

			Assert.That (server.Requests, Is.Empty);
			Assert.That (panel.GeneralChat.IsChecked, Is.True);
			Assert.That (panel.Prompt.Text, Is.Null.Or.Empty);
		}

		/// <summary>
		/// A late cache read cannot post email or restore a draft after the user switches contexts.
		/// </summary>
		[AvaloniaTest]
		public async Task ChangingContextCancelsPendingConversationRead ()
		{
			IFolderEntry[] members = [Member (1), Member (2)];
			var pending = new TaskCompletionSource<ScoutMail?> ();
			var server = new ChatServer ();
			using var http = new HttpClient (server);
			var panel = new ScoutPanel (http) { CurrentConversation = () => members };
			var window = new Window { Content = panel };
			CancellationToken read = default;

			try {
				panel.ReadConversationAsync = (_, token) => {
					read = token;
					return pending.Task;
				};
				panel.ShowConnection (new ScoutConnection ("http://localhost:1234/v1", "tiny-chat"));
				panel.IsVisible = true;
				window.Show ();
				panel.ThisConversation.IsChecked = true;
				panel.Prompt.Text = "Summarize";
				Click (panel.Send);
				Assert.That (panel.Cancel.IsVisible, Is.True);
				Assert.That (panel.ActivityText.Text, Is.EqualTo (Localization.Shell.ScoutReadingConversation));
				Click (panel.NewChat);
				Assert.That (read.IsCancellationRequested, Is.True);
				panel.Prompt.Text = "New draft";
				pending.SetResult (new ScoutMail (["Stale email"], true, true));
				await Dispatcher.UIThread.InvokeAsync (() => { }, DispatcherPriority.Background);
				Assert.That (panel.Prompt.Text, Is.EqualTo ("New draft"));
				Assert.That (panel.Transcript.Children, Is.Empty);
				Assert.That (server.Requests, Is.Empty);
			} finally {
				window.Close ();
			}
		}

		/// <summary>
		/// Missing and encrypted originals are skipped, and a long first email leaves room for the final decision.
		/// </summary>
		[AvaloniaTest]
		public void ConversationExcerptsAreBoundedAndDequoted ()
		{
			IFolderEntry[] members = [Member (2), Member (4), Member (1), Member (3)];
			var mail = ScoutMail.FromConversation (members, member => {
				switch (((ArchiveRow) member).Uid) {
				case 1:
					return MessageStream (new TextPart ("plain") { Text = new string ('a', 7000) });
				case 2:
					throw new FileNotFoundException ();
				case 3:
					var encrypted = new Multipart ("encrypted") { new TextPart ("plain") { Text = "Protected" } };

					encrypted.ContentType.Parameters["protocol"] = "application/pgp-encrypted";
					return MessageStream (encrypted);
				default:
					return MessageStream (new Multipart ("mixed") {
						new TextPart ("plain") { Text = "Approved.\nOn Monday Pat wrote:\n> Earlier proposal" },
						new TextPart ("plain") { Text = "Private attachment", ContentDisposition = new ContentDisposition ("attachment") }
					});
				}
			}, default);

			Assert.That (mail!.Partial, Is.True);
			Assert.That (mail.Messages, Is.EqualTo (new[] { new string ('a', 6000 - "Approved.".Length), "Approved." }));
		}

		/// <summary>
		/// Failed or interrupted turns can be edited without entering the conversation twice.
		/// </summary>
		[AvaloniaTest]
		public async Task RetryAfterFailureAndCancellation ()
		{
			var server = new ChatServer { Status = HttpStatusCode.InternalServerError };
			using var http = new HttpClient (server);
			var panel = new ScoutPanel (http);

			panel.ShowConnection (new ScoutConnection ("http://localhost:1234/v1", "tiny-chat"));
			panel.Prompt.Text = "Question";
			Click (panel.Send);
			Assert.That (panel.Status.Text, Is.EqualTo (string.Format (Localization.Settings.ScoutServerError, 500)));
			Assert.That (server.Requests, Has.Count.EqualTo (1));
			Assert.That (panel.Prompt.Text, Is.EqualTo ("Question"));

			server.Pending = new TaskCompletionSource<HttpResponseMessage> ();
			Click (panel.Send);
			Click (panel.Send);
			Assert.That (server.Requests, Has.Count.EqualTo (2));
			Click (panel.Cancel);
			using var timeout = new CancellationTokenSource (TimeSpan.FromSeconds (5));

			while (panel.Cancel.IsVisible)
				await Task.Delay (10, timeout.Token);

			Assert.That (panel.Prompt.Text, Is.EqualTo ("Question"));
			Assert.That (panel.Transcript.Children, Is.Empty);
			Assert.That (panel.Status.Text, Is.Null.Or.Empty);
			server.Pending = null;
			server.Status = HttpStatusCode.OK;
			panel.Prompt.Text = "Revised question";
			Click (panel.Send);
			Assert.That (server.Requests.Last (), Is.EqualTo (new[] { ("user", "Revised question") }));
		}

		/// <summary>
		/// Both ways of dismissing Scout restore focus and leave the toolbar ready to reopen it.
		/// </summary>
		[AvaloniaTest]
		public void WelcomePanelFollowsTheToolbarToggle ()
		{
			var launcher = new ToggleButton ();
			var panel = new ScoutPanel ();
			var window = new Window { Content = new DockPanel { Children = { launcher, panel } } };

			try {
				panel.Attach (launcher);
				window.Show ();
				Assert.That (panel.IsVisible, Is.False);

				launcher.Focus ();
				window.KeyPressQwerty (PhysicalKey.Enter, RawInputModifiers.None);
				window.KeyReleaseQwerty (PhysicalKey.Enter, RawInputModifiers.None);
				Dispatcher.UIThread.RunJobs ();
				Assert.That (panel.IsVisible, Is.True);
				Assert.That (panel.Welcome.GetVisualDescendants ().OfType<Image> ().Single ().Source, Is.Not.Null);
				Assert.That (panel.Dismiss.IsFocused, Is.True);

				window.KeyPressQwerty (PhysicalKey.Escape, RawInputModifiers.None);
				window.KeyReleaseQwerty (PhysicalKey.Escape, RawInputModifiers.None);
				Assert.That (panel.IsVisible, Is.False);
				Assert.That (launcher.IsChecked, Is.False);
				Assert.That (launcher.IsFocused, Is.True);

				launcher.IsChecked = true;
				Dispatcher.UIThread.RunJobs ();
				Assert.That (panel.Dismiss.IsFocused, Is.True);
				window.KeyPressQwerty (PhysicalKey.Enter, RawInputModifiers.None);
				window.KeyReleaseQwerty (PhysicalKey.Enter, RawInputModifiers.None);
				Assert.That (panel.IsVisible, Is.False);
				Assert.That (launcher.IsChecked, Is.False);
				Assert.That (launcher.IsFocused, Is.True);
			} finally {
				window.Close ();
			}
		}
	}
}
