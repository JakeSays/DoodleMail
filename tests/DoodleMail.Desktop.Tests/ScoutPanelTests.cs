// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using System.Text.Json;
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
		/// Only an explicit local selection replaces the setup invitation.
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

				panel.GeneralChat.IsChecked = true;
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
				panel.GeneralChat.IsChecked = true;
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
				Assert.That (panel.GetVisualDescendants ().OfType<Image> ().Single ().Source, Is.Not.Null);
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
