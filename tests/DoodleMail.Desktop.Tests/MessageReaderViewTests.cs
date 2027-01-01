// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DoodleMail.Storage;
using HyperText.Painting.Printing;
using HyperText.Parsing;
using HyperText.Ui.Common.Html;
using MimeKit;
using NUnit.Framework;

namespace DoodleMail.Desktop.Tests {
	public class MessageReaderViewTests
	{
		Window window = null!;
		MessageReaderView reader = null!;
		readonly List<string> events = new List<string> ();

		[SetUp]
		public void SetUp ()
		{
			Dispatcher.UIThread.Invoke (() => {
				events.Clear ();
				reader = new MessageReaderView { Background = Brushes.White };
				reader.CardOpened += entry => events.Add ("open " + entry.Subject);
				reader.CardResponse += (kind, entry) => events.Add ($"{kind} {entry?.Subject ?? "active"}");
				reader.RecipientSelected += (_, mailbox) => events.Add ("contact " + mailbox.Address);
				reader.LinkActivated += destination => events.Add ("link " + destination);
				reader.DocumentShown += () => events.Add ("shown");
				window = new Window { Width = 800, Height = 500, Content = reader };
				window.Show ();
			});
		}

		[TearDown]
		public void TearDown ()
		{
			Dispatcher.UIThread.Invoke (window.Close);
		}

		static MimeMessage Message (string subject, MimeEntity body)
		{
			return new MimeMessage (new[] { new MailboxAddress ("Ada", "ada@example.test") }, new[] { new MailboxAddress ("Me", "me@example.test") }, subject, body);
		}

		static MimeMessage Html (string subject, string html)
		{
			return Message (subject, new TextPart ("html") { Text = html });
		}

		static ArchiveRow Row (long number, string subject)
		{
			return new ArchiveRow (number, Guid.CreateVersion7 (), subject, $"Sender {number} <sender{number}@example.test>") { Preview = "Preview of " + subject };
		}

		static MessageContent Read (MimeMessage message)
		{
			using var stream = new MemoryStream ();

			message.WriteTo (stream);
			stream.Position = 0;
			return MessageContent.Read (stream, CancellationToken.None);
		}

		static Func<Task<Stream>> Source { get; } = () => Task.FromResult<Stream> (new MemoryStream ());

		async Task ShowAsync (MimeMessage message)
		{
			bool ended = false;

			reader.BeginMessageLoad (null);
			reader.ShowMessage (Read (message), Source, ActionTiming.Start ("test"), () => ended = true);
			await WaitAsync (() => ended);
		}

		static async Task WaitAsync (Func<bool> condition)
		{
			for (int i = 0; i < 300 && !condition (); i++)
				await Task.Delay (10);

			Dispatcher.UIThread.RunJobs ();
			Assert.That (condition (), Is.True, "The reader did not finish in time.");
		}

		async Task ShowConversationAsync (ArchiveRow[] rows, int active, MimeMessage message)
		{
			reader.SetConversation ("Topic", rows[..active], rows[(active + 1)..], rows[active]);
			reader.SetCardResponsesEnabled (true);
			await ShowAsync (message);
		}

		ConversationCard[] Cards => reader.Cards.Children.Cast<ConversationCard> ().ToArray ();

		static void Click (Button button)
		{
			button.RaiseEvent (new RoutedEventArgs (Button.ClickEvent, button));
			Dispatcher.UIThread.RunJobs ();
		}

		static string[] Texts (Visual root)
		{
			return root.GetVisualDescendants ().OfType<TextBlock> ().Select (block => block.Text ?? string.Empty).ToArray ();
		}

		[AvaloniaTest]
		public async Task SingleMessageShowsItsSubjectHeaderAndDesignWithoutFolding ()
		{
			var row = Row (1, "Report");

			reader.SetConversation (null, null, null, row);
			await ShowAsync (Html ("Report", "<!doctype html><style>div{height:120px}</style><body style='margin:0'><div>Text</div><script>document.body.innerHTML=''</script>"));

			var card = Cards.Single ();
			var details = card.Senders!.Children.OfType<Button> ().Last ();

			Assert.That (reader.Subject.Text, Is.EqualTo ("Report"));
			Assert.That (reader.IsDocumentVisible && reader.CanPrint && reader.CanSave, Is.True);
			Assert.That (reader.VisibleCard, Is.SameAs (row));
			Assert.That (card.Message!.Body!.Viewer.Document!.Body!.TextContent, Does.StartWith ("Text"));
			Assert.That (card.Message.Body.Viewer.Bounds.Height, Is.EqualTo (120));
			Assert.That (AutomationProperties.GetName (details), Is.EqualTo ("Message details"));
			Assert.That (card.Notices!.IsVisible || card.CanToggle, Is.False);
			Assert.That (events, Is.EqualTo (new[] { "shown" }));

			// Measure the pressed state directly rather than waiting for the theme's transition.
			card.Face.Transitions = null;
			var point = card.Face.TranslatePoint (new Point (4, 10), window)!.Value;
			var origin = card.Header.TranslatePoint (default, window);

			window.MouseMove (point);
			window.MouseDown (point, MouseButton.Left);
			Assert.That (card.Face.IsPressed, Is.True);
			Assert.That (card.Header.TranslatePoint (default, window), Is.EqualTo (origin));
			window.MouseUp (point, MouseButton.Left);
			Assert.That (card.Body!.IsVisible, Is.True);
			Assert.That (events, Has.Count.EqualTo (1));
		}

		[AvaloniaTest]
		public async Task OpeningAnotherCardKeepsTheFirstMessageAndBothPlaces ()
		{
			var rows = Enumerable.Range (1, 6).Select (i => Row (i, "Message " + i)).ToArray ();

			await ShowConversationAsync (rows, 1, Html ("Message 2", "<div style='height:900px'>Second</div>"));

			Assert.That (reader.Subject.Text, Is.EqualTo ("Topic"));
			Assert.That (Cards.Select (card => card.Entry), Is.EqualTo (rows));
			Assert.That (Cards.Select (card => card.Message != null), Is.EqualTo (new[] { false, true, false, false, false, false }));
			Assert.That (reader.CardSource (rows[1]), Is.SameAs (Source));
			// The active message starts at the top, although there is one before it.
			Assert.That (Cards[1].TranslatePoint (default, reader.Scroller)!.Value.Y, Is.EqualTo (0).Within (0.5));

			reader.Scroller.Offset = new Vector (0, reader.Scroller.ScrollBarMaximum.Y);
			Dispatcher.UIThread.RunJobs ();
			var fourth = Cards[3];
			var second = Cards[1].Message;
			double top = fourth.TranslatePoint (default, reader.Scroller)!.Value.Y;

			Click (fourth.Face);
			Assert.That (events, Is.EqualTo (new[] { "shown", "open Message 4" }));
			reader.SetConversation ("Topic", rows[..3], rows[4..], rows[3]);
			reader.BeginMessageLoad (null);
			Assert.That (Texts (fourth), Does.Contain ("Loading message..."));
			Assert.That (reader.IsDocumentVisible, Is.False);
			await ShowAsync (Html ("Message 4", "<div style='height:700px'>Fourth</div>"));

			Assert.That (Cards[3], Is.SameAs (fourth));
			Assert.That (Cards[1].Message, Is.SameAs (second));
			Assert.That (ScoutMail.FromBody (reader.ReplyBody (rows[1]))!.Messages, Is.EqualTo (new[] { "Second" }));
			Assert.That (ScoutMail.FromBody (reader.ReplyBody (null))!.Messages, Is.EqualTo (new[] { "Fourth" }));
			Assert.That (second!.Body!.Viewer.Document, Is.Not.Null);
			Assert.That (fourth.TranslatePoint (default, reader.Scroller)!.Value.Y, Is.EqualTo (top).Within (1));

			Click (Cards[1].Responses!.Reply);
			Click (fourth.Responses!.ReplyAll);
			fourth.Responses.ForwardAttachment.RaiseEvent (new RoutedEventArgs (MenuItem.ClickEvent));
			Assert.That (events.Skip (3), Is.EqualTo (new[] { "Reply Message 2", "ReplyAll active", "ForwardAttachment active" }));
		}

		[AvaloniaTest]
		public async Task SummarySourcesRevealTheActiveCardOrRequestAnotherMember ()
		{
			var rows = new[] { Row (1, "First"), Row (2, "Second") };

			await ShowConversationAsync (rows, 1, Html ("Second", "<div style='height:900px'>Second</div>"));
			var message = Cards[1].Message;

			Click (Cards[1].Face);
			reader.RevealConversationCard (rows[1]);
			Dispatcher.UIThread.RunJobs ();

			Assert.That (Cards[1].Message, Is.SameAs (message));
			Assert.That (Cards[1].Body!.IsVisible, Is.True);
			Assert.That (Cards[1].TranslatePoint (default, reader.Scroller)!.Value.Y, Is.EqualTo (0).Within (1));
			Assert.That (events, Is.EqualTo (new[] { "shown" }));

			reader.RevealConversationCard (rows[0]);
			Assert.That (events.Last (), Is.EqualTo ("open First"));
		}

		[AvaloniaTest]
		public async Task FoldingKeepsOnlyTheActiveMessageInMemory ()
		{
			var rows = Enumerable.Range (1, 3).Select (i => Row (i, "Message " + i)).ToArray ();

			await ShowConversationAsync (rows, 0, Html ("Message 1", "First"));
			reader.SetConversation ("Topic", rows[..1], rows[2..], rows[1]);
			await ShowAsync (Html ("Message 2", "Second"));

			var first = Cards[0].Message!;
			var second = Cards[1].Message!;

			Click (Cards[0].Face);
			Assert.That (Cards[0].Message, Is.Null);
			Assert.That (first.Body!.Viewer.Document, Is.Null);
			Assert.That (reader.CardSource (rows[0]), Is.Null);
			Assert.That (Texts (Cards[0]), Does.Contain ("Preview of Message 1"));

			Click (Cards[1].Face);
			Assert.That (Cards[1].Body!.IsVisible || Cards[1].Responses!.IsVisible, Is.False);
			Assert.That (reader.CardSource (rows[1]), Is.Null);
			Assert.That (reader.IsDocumentVisible, Is.True);

			Click (Cards[1].Face);
			Assert.That (Cards[1].Body!.IsVisible && Cards[1].Responses!.IsVisible, Is.True);
			Assert.That (Cards[1].Message, Is.SameAs (second));
			Assert.That (second.Body!.Viewer.Document, Is.Not.Null);
			Assert.That (reader.CardSource (rows[1]), Is.Not.Null);
			Assert.That (events.Where (text => text.StartsWith ("open")), Is.Empty);

			Click (Cards[0].Face);
			Assert.That (events.Last (), Is.EqualTo ("open Message 1"));
		}

		[AvaloniaTest]
		public async Task OnlyTheOpenActiveMessageIsAvailableToOtherPanels ()
		{
			var rows = Enumerable.Range (1, 2).Select (i => Row (i, "Message " + i)).ToArray ();
			string? visible = null;

			reader.VisibleMessageChanged += () => visible = reader.VisibleMessage?.Headers.Subject;
			await ShowConversationAsync (rows, 0, Html ("Message 1", "First"));
			Assert.That (visible, Is.EqualTo ("Message 1"));

			Click (Cards[0].Face);
			Assert.That (visible, Is.Null);
			Click (Cards[0].Face);
			Assert.That (visible, Is.EqualTo ("Message 1"));

			reader.SetConversation ("Topic", rows[..1], null, rows[1]);
			reader.BeginMessageLoad (null);
			Assert.That (visible, Is.Null);
			await ShowAsync (Html ("Message 2", "Second"));
			Assert.That (visible, Is.EqualTo ("Message 2"));

			// The first message is still open, but it is not the active one.
			Click (Cards[0].Face);
			Assert.That (visible, Is.EqualTo ("Message 2"));
			reader.ShowNotice ("Offline");
			Assert.That (visible, Is.Null);
		}

		/// <summary>
		/// A source of a summary opens like any other card. The active message unfolds and returns to the top without loading again.
		/// </summary>
		[AvaloniaTest]
		public async Task SummarySourceOpensItsCardOrReturnsToTheActiveOne ()
		{
			var rows = Enumerable.Range (1, 3).Select (i => Row (i, "Message " + i)).ToArray ();

			await ShowConversationAsync (rows, 1, Html ("Message 2", "<div style='height:900px'>Second</div>"));

			var card = Cards[1];
			var message = card.Message;

			reader.Scroller.Offset = new Vector (0, reader.Scroller.Offset.Y + 300);
			Dispatcher.UIThread.RunJobs ();
			Assert.That (card.TranslatePoint (default, reader.Scroller)!.Value.Y, Is.EqualTo (-300).Within (0.5));
			reader.RevealConversationCard (rows[1]);
			Dispatcher.UIThread.RunJobs ();
			Assert.That (card.TranslatePoint (default, reader.Scroller)!.Value.Y, Is.EqualTo (0).Within (0.5));

			Click (card.Face);
			Assert.That (reader.VisibleMessage, Is.Null);
			reader.RevealConversationCard (rows[1]);
			Dispatcher.UIThread.RunJobs ();
			Assert.That (card.TranslatePoint (default, reader.Scroller)!.Value.Y, Is.EqualTo (0).Within (0.5));
			Assert.That (card.Body!.IsVisible, Is.True);
			Assert.That (card.Message, Is.SameAs (message));
			Assert.That (reader.VisibleMessage, Is.Not.Null);
			Assert.That (reader.CardSource (rows[1]), Is.Not.Null);
			Assert.That (events, Is.EqualTo (new[] { "shown" }));

			reader.RevealConversationCard (rows[2]);
			Assert.That (events.Last (), Is.EqualTo ("open Message 3"));
		}

		[AvaloniaTest]
		public void StylesAndPicturesDoNotShortenTheTextForScout ()
		{
			var filler = new string ('a', 300 * 1024);
			var content = Read (Html ("Invoice", $"<title>Title</title><style>p::before{{content:'{filler}'}}</style><script>{filler}</script>" +
				$"<img src='data:image/png;base64,{filler}'><p>Pay by <a href='https://example.test/'>Friday</a>.</p>"));
			var mail = ScoutMail.FromMessage (content)!;

			Assert.That (mail.Messages, Is.EqualTo (new[] { "Pay by Friday." }));
			Assert.That (mail.Partial, Is.False);

			mail = ScoutMail.FromMessage (Read (Html ("Long", $"<p>{filler}</p>")))!;
			Assert.That (mail.Messages.Single (), Has.Length.EqualTo (ScoutMail.MaxText));
			Assert.That (mail.Partial, Is.True);
		}

		[AvaloniaTest]
		public async Task PreviousMessageStaysOnTheScreenUntilTheNextOneIsReady ()
		{
			var first = Row (1, "First");
			var second = Row (2, "Second");
			bool superseded = false, ended = false;

			reader.SetConversation (null, null, null, first);
			await ShowAsync (Html ("First", "First body"));

			var card = Cards.Single ();

			reader.SetConversation (null, null, null, second);
			reader.BeginMessageLoad (null);
			Assert.That (reader.CanSave || reader.CanPrint, Is.False);
			reader.ShowMessage (Read (Html ("Second", "Old body")), Source, ActionTiming.Start ("test"), () => superseded = true);
			Assert.That (Cards.Single (), Is.SameAs (card));
			Assert.That (card.Message!.Body!.Viewer.Document, Is.Not.Null);
			Assert.That (reader.Cards.IsHitTestVisible, Is.False);

			reader.ShowMessage (Read (Html ("Second", "New body")), Source, ActionTiming.Start ("test"), () => ended = true);
			Assert.That (superseded, Is.True);
			await WaitAsync (() => ended);

			Assert.That (Cards.Single ().Entry, Is.SameAs (second));
			Assert.That (Cards.Single ().Message!.Body!.Viewer.Document!.Body!.TextContent, Does.StartWith ("New body"));
			Assert.That (reader.Subject.Text, Is.EqualTo ("Second"));
			Assert.That (reader.Cards.IsHitTestVisible, Is.True);
			Assert.That (events, Is.EqualTo (new[] { "shown", "shown" }));
		}

		/// <summary>
		/// A long summary leaves half of the pane to the message, which does not move while the next one is being prepared.
		/// </summary>
		[AvaloniaTest]
		public async Task SummaryLeavesRoomForTheMessageAndDoesNotMoveIt ()
		{
			var connection = new ScoutConnection ("http://localhost:1234/v1", "tiny-chat");
			var reply = string.Join ('\n', Enumerable.Range (1, 100).Select (i => "Point " + i));

			reader.VisibleMessageChanged += () => reader.Summary.Reset (reader.VisibleMessage == null ? null : connection, false);
			reader.SetConversation (null, null, null, Row (1, "First"));
			await ShowAsync (Html ("First", "<div style='height:900px'>First</div>"));
			window.UpdateLayout ();

			double collapsed = reader.Scroller.TranslatePoint (default, reader)!.Value.Y;

			Assert.That (reader.Summary.IsVisible, Is.True);
			Assert.That (reader.Summary.TranslatePoint (default, reader)!.Value.Y, Is.GreaterThan (reader.Subject.TranslatePoint (default, reader)!.Value.Y));

			reader.Summary.ShowReply (reply, ScoutMail.FromMessage (reader.VisibleMessage!)!, null);
			window.UpdateLayout ();

			double top = reader.Scroller.TranslatePoint (default, reader)!.Value.Y;

			Assert.That (reader.SummaryScroll.Bounds.Height, Is.EqualTo (reader.Bounds.Height / 2).Within (1));
			Assert.That (reader.Scroller.Bounds.Height, Is.GreaterThan (reader.Bounds.Height / 3));

			reader.SetConversation (null, null, null, Row (2, "Second"));
			reader.BeginMessageLoad (null);
			window.UpdateLayout ();
			Assert.That (reader.Summary.IsVisible, Is.False);
			Assert.That (reader.Scroller.TranslatePoint (default, reader)!.Value.Y, Is.EqualTo (top));

			await ShowAsync (Html ("Second", "Second"));
			window.UpdateLayout ();
			Assert.That (reader.Summary.IsVisible, Is.True);
			Assert.That (reader.Summary.Reply, Is.Null);
			Assert.That (reader.Scroller.TranslatePoint (default, reader)!.Value.Y, Is.EqualTo (collapsed));

			reader.ShowNotice ("Nothing to show");
			window.UpdateLayout ();
			Assert.That (reader.SummaryScroll.Bounds.Height, Is.Zero);
		}

		[AvaloniaTest]
		public async Task NoticeInAConversationLeavesTheOtherCardsUsable ()
		{
			var rows = Enumerable.Range (1, 3).Select (i => Row (i, "Message " + i)).ToArray ();

			reader.SetConversation ("Topic", rows[..1], rows[2..], rows[1]);
			reader.ShowNotice ("Cannot read message: offline");

			Assert.That (Cards, Has.Length.EqualTo (3));
			Assert.That (Texts (Cards[1]), Does.Contain ("Cannot read message: offline"));
			Assert.That (reader.CanSave || reader.IsDocumentVisible, Is.False);
			Click (Cards[2].Face);
			Assert.That (events, Is.EqualTo (new[] { "open Message 3" }));

			reader.SetConversation (null, null, null);
			reader.ShowNotice ("3 messages selected.");
			Assert.That (Cards, Is.Empty);
			Assert.That (reader.Notice.Text, Is.EqualTo ("3 messages selected."));

			reader.SetConversation (null, null, null, rows[0]);
			await ShowAsync (Html ("Message 1", "First"));
			Assert.That (reader.Notice.Text, Is.Empty);
			reader.ShowEmpty ();
			Assert.That (Cards, Is.Empty);
			Assert.That (reader.EmptyState.IsVisible, Is.True);
		}

		[AvaloniaTest]
		public async Task MessageThatJoinsAConversationKeepsItsBodyAndPlace ()
		{
			var rows = Enumerable.Range (1, 3).Select (i => Row (i, "Message " + i)).ToArray ();

			reader.SetConversation (null, null, null, rows[1]);
			await ShowAsync (Html ("Message 2", "<div style='height:900px'>Second</div>"));
			reader.Scroller.Offset = new Vector (0, 100);
			Dispatcher.UIThread.RunJobs ();

			var card = Cards.Single ();
			var body = card.Message!.Body;
			double top = card.TranslatePoint (default, reader.Scroller)!.Value.Y;

			reader.SetConversation ("Topic", rows[..1], rows[2..], rows[1]);
			Dispatcher.UIThread.RunJobs ();
			Assert.That (Cards, Has.Length.EqualTo (3));
			Assert.That (Cards[1], Is.SameAs (card));
			Assert.That (card.Message.Body, Is.SameAs (body));
			Assert.That (card.TranslatePoint (default, reader.Scroller)!.Value.Y, Is.EqualTo (top).Within (1));
			Assert.That (card.CanToggle, Is.True);
			Assert.That (reader.CardSource (rows[1]), Is.Not.Null);

			// Expanding a search result shows its header instead.
			reader.SetConversation (null, null, null, rows[1]);
			reader.SetConversation ("Topic", rows[..1], rows[2..], rows[1], new HashSet<(Guid, long)> { (rows[1].EmailId, rows[1].Uid) });
			Dispatcher.UIThread.RunJobs ();
			Assert.That (card.TranslatePoint (default, reader.Scroller)!.Value.Y, Is.EqualTo (0).Within (0.5));
			Assert.That (Cards.Select (c => c.SearchLabel.Text), Is.EqualTo (new[] { "Context", "Match", "Context" }));
		}

		[AvaloniaTest]
		public async Task PicturesAboveTheVisiblePartDoNotMoveTheText ()
		{
			var rows = Enumerable.Range (1, 2).Select (i => Row (i, "Message " + i)).ToArray ();

			await ShowConversationAsync (rows, 0, Html ("Message 1", "<div style='height:600px'>First</div>"));
			reader.SetConversation ("Topic", rows[..1], null, rows[1]);
			await ShowAsync (Html ("Message 2", "<div style='height:900px'>Second</div>"));
			reader.Scroller.Offset = new Vector (0, Cards[1].TranslatePoint (default, reader.Cards)!.Value.Y + 50);
			Dispatcher.UIThread.RunJobs ();

			double top = Cards[1].TranslatePoint (default, reader.Scroller)!.Value.Y;
			double height = Cards[0].Bounds.Height;

			// A larger margin has the same effect as a picture that arrives.
			Cards[0].Message!.Body!.Margin = new Thickness (0, 0, 0, 150);
			Dispatcher.UIThread.RunJobs ();
			Assert.That (Cards[0].Bounds.Height, Is.EqualTo (height + 150));
			Assert.That (Cards[1].TranslatePoint (default, reader.Scroller)!.Value.Y, Is.EqualTo (top).Within (1));
		}

		[AvaloniaTest]
		public async Task PicturesInTwoMessagesAtOnceDoNotMoveTheText ()
		{
			const string picture = "<div id='picture'></div>";
			var rows = Enumerable.Range (1, 2).Select (i => Row (i, "Message " + i)).ToArray ();

			await ShowConversationAsync (rows, 0, Html ("Message 1", picture + "<div style='height:600px'>First</div>"));
			reader.SetConversation ("Topic", rows[..1], null, rows[1]);
			await ShowAsync (Html ("Message 2", picture + "<div style='height:200px'>Second</div><p>Visible</p><div style='height:900px'></div>"));

			var viewers = Cards.Select (card => card.Message!.Body!.Viewer).ToArray ();

			reader.Scroller.Offset = new Vector (0, viewers[1].TranslatePoint (new Point (0, 150), reader.Cards)!.Value.Y);
			Dispatcher.UIThread.RunJobs ();

			double offset = reader.Scroller.Offset.Y;
			double end = viewers[1].TranslatePoint (new Point (0, viewers[1].Bounds.Height), reader.Scroller)!.Value.Y;

			// The rule has the same effect as pictures that arrive in both messages.
			foreach (var viewer in viewers)
				viewer.UserStyleSheet += "#picture{height:250px}";

			Dispatcher.UIThread.RunJobs ();
			Assert.That (reader.Scroller.Offset.Y, Is.EqualTo (offset + 500).Within (1));
			Assert.That (viewers[1].TranslatePoint (new Point (0, viewers[1].Bounds.Height), reader.Scroller)!.Value.Y, Is.EqualTo (end).Within (1));
		}

		[AvaloniaTest]
		public void PreviewUsesTheReadingFontAndTreatsTheSnippetAsText ()
		{
			const string snippet = "From <em>Ada</em> & team\nhttps://example.test/";
			var headers = new MessageHeaders ("Subject", new HeaderAddresses ([new MailboxAddress ("Ada", "ada@example.test")], [new MailboxAddress ("", "me@example.test")], []), null);
			var font = Preferences.User.Typography.Reading;

			foreach (var text in new[] { snippet, " " }) {
				var row = new InboxRow (Guid.NewGuid (), new MailKit.UniqueId (1), headers, null, false, text);

				reader.SetConversation (null, null, null, row);
				reader.BeginMessageLoad (row);

				var card = Cards.Single ();
				var body = (TextBlock) card.Body!.Child!;

				Assert.That (body.Text, Is.EqualTo (string.IsNullOrWhiteSpace (text) ? "Loading message..." : text));
				Assert.That (body.FontFamily.Name, Is.EqualTo (font.Family));
				Assert.That (body.FontSize, Is.EqualTo (font.Points * 96 / 72).Within (0.01));
				Assert.That (reader.Subject.Text, Is.EqualTo ("Subject"));
				Assert.That (reader.CanSave || reader.IsDocumentVisible, Is.False);
				Assert.That (card.Responses, Is.Null);
				Assert.That (card.GetVisualDescendants ().OfType<Button> ().Any (button => AutomationProperties.GetName (button) == "Message details"), Is.False);
				Assert.That (events, Is.Empty);
			}
		}

		[AvaloniaTest]
		public async Task OnlyPlainTextFollowsTheThemeOfTheReader ()
		{
			var surface = Color.FromRgb (0x29, 0x29, 0x29);

			reader.SetConversation (null, null, null, Row (1, "Plain"));
			await ShowAsync (Message ("Plain", new TextPart ("plain") { Text = "Line one\nhttps://example.test/ <b>no markup</b>" }));

			var viewer = Cards.Single ().Message!.Body!.Viewer;

			Assert.That (viewer.Document!.Body!.TextContent, Does.Contain ("<b>no markup</b>"));
			Assert.That (viewer.ColorScheme, Is.EqualTo (ColorScheme.Light));
			Assert.That (viewer.UserStyleSheet, Does.Not.Contain ("background"));
			reader.Background = new SolidColorBrush (surface);
			Assert.That (viewer.ColorScheme, Is.EqualTo (ColorScheme.Dark));
			Assert.That (viewer.UserStyleSheet, Does.Contain ("background:#292929;color:#fff"));

			reader.SetConversation (null, null, null, Row (2, "Designed"));
			await ShowAsync (Html ("Designed", "Text"));
			viewer = Cards.Single ().Message!.Body!.Viewer;
			Assert.That (viewer.ColorScheme, Is.EqualTo (ColorScheme.Light));
			Assert.That (viewer.UserStyleSheet, Does.Not.Contain ("background"));
		}

		[AvaloniaTest]
		public void ReadingFontOnlyOverridesTheDesignWhereThePreferencesAskForIt ()
		{
			var font = new MailFont ("Example Sans", 14);

			Assert.That (MessageBodyView.CreateSheet (new MailTypography (font, font, false, false).ReaderCss (true), null), Does.Not.Contain ("important"));
			Assert.That (MessageBodyView.CreateSheet (new MailTypography (font, font, true, false).ReaderCss (true), null),
				Does.Contain ("body,body *{font-family:'Example Sans',sans-serif!important;}").And.Not.Contain ("font-size"));
			Assert.That (MessageBodyView.CreateSheet (new MailTypography (font, font, false, false).ReaderCss (false), null),
				Does.Contain ("'Example Sans'").And.Contain ("font-size:14pt!important"));
		}

		[AvaloniaTest]
		public async Task HeaderRoutesFromToAndCcByMailboxNotDisplayName ()
		{
			var ada = new MailboxAddress ("Lovelace, Ada <Research>", "ada@example.test");
			var message = Html ("Team", "Text");

			message.From.Clear ();
			message.From.Add (new MailboxAddress (ada.Name, "author@example.test"));
			message.From.Add (new MailboxAddress ("", "coauthor@example.test"));
			message.To.Clear ();
			message.To.Add (new GroupAddress ("Team & Co", [ada]));
			message.To.Add (new GroupAddress ("Undisclosed"));
			message.Cc.Add (new MailboxAddress ("", "copy@example.test"));
			reader.SetConversation (null, null, null, Row (1, "Team"));
			await ShowAsync (message);

			var card = Cards.Single ();
			var buttons = card.GetVisualDescendants ().OfType<Button> ().Where (button => button.Classes.Contains ("recipient")).ToArray ();

			Assert.That (string.Join (" ", Texts (card.Senders!)), Is.EqualTo ($"{ada.Name} , coauthor@example.test"));
			Assert.That (card.Recipients!.Children.Select (row => string.Join (" ", Texts (row))),
				Is.EqualTo (new[] { $"To: Team & Co: {ada.Name} ; , Undisclosed: ;", "Cc: copy@example.test" }));
			Assert.That (buttons.Select (button => ToolTip.GetTip (button)), Is.EqualTo (new[] { "author@example.test", "coauthor@example.test", "ada@example.test", "copy@example.test" }));

			foreach (var button in buttons)
				Click (button);

			Assert.That (events.Skip (1), Is.EqualTo (new[] { "contact author@example.test", "contact coauthor@example.test", "contact ada@example.test", "contact copy@example.test" }));
			Assert.That (card.Body!.IsVisible, Is.True);
		}

		[AvaloniaTest]
		public async Task AttachmentAndSecurityControlsBelongToTheirMessage ()
		{
			const string name = "report [final].pdf";
			var rows = Enumerable.Range (1, 2).Select (i => Row (i, "Message " + i)).ToArray ();
			var file = new MimePart ("application", "pdf") { FileName = name, Content = new MimeContent (new MemoryStream ([1, 2, 3])), ContentDisposition = new ContentDisposition ("attachment") };
			var locked = new Multipart ("encrypted") { new MimePart ("application", "pgp-encrypted"), new MimePart ("application", "octet-stream") };

			await ShowConversationAsync (rows, 0, Message ("Message 1", new Multipart ("mixed") { new TextPart ("html") { Text = "<p>A notice written by the sender</p>" }, file }));

			var card = Cards[0];
			var notices = card.Notices!;

			Assert.That (notices.IsVisible && notices.AttachmentScroll.IsVisible, Is.True);
			Assert.That (notices.EncryptionRow.IsVisible || notices.SignatureRow.IsVisible || notices.PictureBanner.IsVisible, Is.False);
			Assert.That (Texts (notices.Attachments), Is.EqualTo (new[] { name, "application/pdf" }));
			Assert.That (Texts (card), Does.Not.Contain ("A notice written by the sender"));

			locked.ContentType.Parameters["protocol"] = "application/pgp-encrypted";
			reader.SetConversation ("Topic", rows[..1], null, rows[1]);
			await ShowAsync (Message ("Message 2", locked));
			card = Cards[1];
			notices = card.Notices!;
			Assert.That (notices.EncryptionRow.IsVisible && notices.UnlockButton.IsVisible, Is.True);
			Assert.That (notices.EncryptionStatus.Text, Is.EqualTo ("Encrypted with OpenPGP"));
			Assert.That (Texts (card.Body!), Is.EqualTo (new[] { "Unlock this message to read its body and attachments." }));
			Assert.That (reader.CanSave, Is.True);
			Assert.That (reader.IsDocumentVisible || reader.CanPrint || card.CanToggle || card.Responses!.IsEnabled, Is.False);
			Assert.That (events, Is.EqualTo (new[] { "shown" }));
			Assert.That (Cards[0].Notices!.AttachmentScroll.IsVisible, Is.True);
		}

		[AvaloniaTest]
		public async Task SignatureNoticeShowsTheMostImportantFinding ()
		{
			var signed = new Multipart ("signed") { new TextPart ("plain") { Text = "Text" }, new MimePart ("application", "pgp-signature") { Content = new MimeContent (new MemoryStream ("none"u8.ToArray ())) } };

			signed.ContentType.Parameters["protocol"] = "application/pgp-signature";
			reader.SetConversation (null, null, null, Row (1, "Signed"));
			await ShowAsync (Message ("Signed", signed));

			var card = Cards.Single ();
			var finding = card.Message!.Signature!;

			Assert.That (card.Notices!.SignatureRow.IsVisible, Is.True);
			Assert.That (card.Notices.SignatureStatus.Text, Is.EqualTo (finding.Text));
			Assert.That (card.Notices.SignatureIcon.Classes, Does.Contain (finding.Mark.ToString ()));
			Assert.That (card.Message.Content.Attachments, Is.Empty);
		}

		[AvaloniaTest]
		public async Task OnlyWebAndMailLinksLeaveTheMessage ()
		{
			const string html = "<style>a{display:block;height:30px}body{margin:0}</style><a href='https://example.test/a?b=1&amp;c=2'>Web</a><a href='mailto:?subject=Hi'>Mail</a>" +
				"<a href='file:///C:/test'>File</a><a href='//example.test'>Relative</a><a href='javascript:void(0)'>Script</a>";

			reader.SetConversation (null, null, null, Row (1, "Links"));
			await ShowAsync (Html ("Links", "<!doctype html>" + html));

			var viewer = Cards.Single ().Message!.Body!.Viewer;

			for (int i = 0; i < 5; i++) {
				var point = viewer.TranslatePoint (new Point (10, 30 * i + 10), window)!.Value;

				window.MouseMove (point);
				Assert.That (ToolTip.GetTip (viewer), Is.EqualTo (i switch { 0 => "https://example.test/a?b=1&c=2", 1 => "mailto:?subject=Hi", _ => null }));
				window.MouseDown (point, MouseButton.Left);
				window.MouseUp (point, MouseButton.Left);
			}

			Assert.That (events.Skip (1), Is.EqualTo (new[] { "link https://example.test/a?b=1&c=2", "link mailto:?subject=Hi" }));
		}

		[AvaloniaTest]
		public async Task SelectionBelongsToTheRequestedMessage ()
		{
			var rows = Enumerable.Range (1, 2).Select (i => Row (i, "Message " + i)).ToArray ();

			await ShowConversationAsync (rows, 0, Html ("Message 1", "First"));
			reader.SetConversation ("Topic", rows[..1], null, rows[1]);
			await ShowAsync (Html ("Message 2", "Second"));
			Assert.That (await reader.SelectedTextAsync (), Is.Empty);
			Cards[0].Message!.Body!.Viewer.SelectAll ();
			Assert.That (await reader.SelectedTextAsync (), Is.Empty);
			Assert.That (await reader.SelectedTextAsync (rows[0]), Is.EqualTo ("First"));
			Cards[1].Message!.Body!.Viewer.SelectAll ();
			Assert.That (await reader.SelectedTextAsync (), Is.EqualTo ("Second"));
			reader.ShowNotice ("Offline");
			Assert.That (await reader.SelectedTextAsync (), Is.Null);
		}

		[AvaloniaTest]
		public async Task ReplyCopiesTheSelectedPartWithItsDesign ()
		{
			reader.SetConversation (null, null, null, Row (1, "Selection"));
			reader.Background = new SolidColorBrush (Color.FromRgb (0x29, 0x29, 0x29));
			await ShowAsync (Html ("Selection", "<!doctype html><style>.mark{color:red}</style><p id='one'>One two</p><div class='mark'><p id='two'>Three <b>four</b> five</p><p>Six</p></div>"));

			var body = reader.FindBody ()!;
			var document = body.Viewer.Document!;
			var root = document.DocumentElement!;

			Assert.That (body.CopySelection (), Is.Null);

			var before = root.OuterHtml;

			document.Selection.SetBaseAndExtent (document.FindElementById ("one")!.FirstChild!, 4, document.FindElementById ("two")!.LastChild!, 3);
			body.Viewer.Focus ();
			Dispatcher.UIThread.RunJobs ();

			var copy = SelectedMarkup.Read (document);

			Assert.That (copy, Does.StartWith ("<!DOCTYPE html>").And.Contain (".mark{color:red}"));
			Assert.That (copy, Does.Contain ("<p id=\"one\">two</p><div class=\"mark\"><p id=\"two\">Three <b>four</b> fi</p></div>"));
			Assert.That (copy, Does.Not.Contain ("292929"));
			Assert.That (root.OuterHtml, Is.EqualTo (before));

			body.Viewer.SelectAll ();
			Assert.That (body.CopySelection (), Does.Contain ("One two").And.Contain ("Six"));
		}

		static MimeMessage Encoded (string? charset, byte[] html)
		{
			var part = new TextPart ("html") { Content = new MimeContent (new MemoryStream (html)), ContentTransferEncoding = ContentEncoding.Base64 };

			part.ContentType.Charset = charset;
			return Message ("Encoded", part);
		}

		static byte[] Bytes (string text)
		{
			// Each character stands for one byte.
			return System.Text.Encoding.Latin1.GetBytes (text);
		}

		[AvaloniaTest]
		public void BodyIsDecodedWithItsEncoding ()
		{
			var cases = new (string? Charset, string Bytes, string Expected)[] {
				("iso-8859-1", "\u0093a\u0094 \u0096 5 \u0080", "“a” – 5 €"),
				("windows-1251", "\u00cc\u00e8\u00f0", "Мир"),
				("utf-8", "\u00c3\u00a9", "é"),
				(null, "<meta charset=koi8-r>\u00ed\u00c9\u00d2", "Мир"),
				(null, "\u00c3\u00a9t\u00c3\u00a9", "été"),
				("us-ascii", "\u00c3\u00a9t\u00c3\u00a9", "été")
			};

			foreach (var (charset, bytes, expected) in cases) {
				var content = Read (Encoded (charset, Bytes (bytes)));

				Assert.That (content.Html, Does.EndWith (expected), charset);
				Assert.That (content.Authored!.Bytes, Is.EqualTo (Bytes (bytes)), charset);
				Assert.That (content.Authored.Charset, Is.EqualTo (charset));
			}

			Assert.That (Read (Message ("Plain", new TextPart ("plain") { Text = "Text" })).Authored, Is.Null);
		}

		[AvaloniaTest]
		public async Task OldHebrewMessagesHaveTheRightOrderOfLetters ()
		{
			const string style = "<body style='margin:0;font:40px Arial'>";

			// The word is stored as it appears on the screen, so its first letter comes last.
			var visual = await DrawAsync (Encoded ("iso-8859-8", Bytes (style + "\u00ed\u00e5\u00ec\u00f9")));
			var logical = await DrawAsync (Html ("Logical", style + "שלום"));
			var wrong = await DrawAsync (Html ("Wrong", style + "םולש"));

			// The letters can be a fraction of a pixel away, because their places are calculated from the other side.
			Assert.That (Difference (visual, logical) * 5, Is.LessThan (Difference (visual, wrong)));

			// Most Hebrew messages use this name for the usual order.
			Assert.That (await DrawAsync (Encoded ("iso-8859-8-i", Bytes (style + "\u00f9\u00ec\u00e5\u00ed"))), Is.EqualTo (logical));
		}

		static long Difference (byte[] first, byte[] second)
		{
			return first.Zip (second).Sum (pair => (long) Math.Abs (pair.First - pair.Second));
		}

		async Task<byte[]> DrawAsync (MimeMessage message)
		{
			reader.SetConversation (null, null, null, Row (1, "Drawing"));
			await ShowAsync (message);

			// Windows are not really drawn in these tests, but printed pages are.
			var pages = await Cards.Single ().Message!.Body!.Viewer.Paginate (new PrintOptions ());
			const int width = 300, height = 150;
			var pixels = GC.AllocateArray<byte> (width * height * 4, pinned: true);

			pages.DrawPage (0, new System.Drawing.Rectangle (0, 0, width, height), 96, System.Runtime.InteropServices.Marshal.UnsafeAddrOfPinnedArrayElement (pixels, 0), width * 4);
			Assert.That (pixels.Count (value => value < 100), Is.InRange (300, pixels.Length / 2));
			return pixels;
		}

		[AvaloniaTest]
		public async Task BlockedPicturesOfferADownloadAndPermissionsByHost ()
		{
			reader.SetConversation (null, null, null, Row (1, "Pictures"));
			await ShowAsync (Html ("Pictures", "<div style='background:url(https://b.example.test/x.png);height:20px'></div><img src='https://a_1.example.test/y.png'><img src='http://127.0.0.1/z.png'>"));

			var notices = Cards.Single ().Notices!;
			var options = notices.PicturePermissions.Items.Cast<MenuItem> ().Select (item => ((TextBlock) item.Header!).Text);

			await WaitAsync (() => notices.PictureBanner.IsVisible);
			Assert.That (notices.PictureStatus.Text, Is.EqualTo ("Remote images were blocked to protect your privacy."));
			Assert.That (notices.DownloadPictures.IsVisible, Is.True);
			Assert.That (options, Is.EqualTo (new[] { "Always allow images from a_1.example.test", "Always allow images from b.example.test", "Always allow images from *.example.test" }));

			reader.SetTrustedImageHosts (["B.example.test"]);
			Assert.That (options, Is.EqualTo (new[] { "Always allow images from a_1.example.test", "Stop allowing images from b.example.test", "Always allow images from *.example.test" }));

			reader.SetTrustedImageHosts (["*.example.test"]);
			Assert.That (options, Is.EqualTo (new[] { "Stop allowing images from *.example.test" }));
		}
	}
}
