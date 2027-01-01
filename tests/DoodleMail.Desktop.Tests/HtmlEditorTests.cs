// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HyperText.Ui.Avalonia.Menus;
using HyperText.Ui.Avalonia.Viewer;
using HyperText.Ui.Common.Menus;
using MimeKit;
using NUnit.Framework;
using SkiaSharp;
using ResourceProvider = HyperText.Painting.Loading.ResourceProvider;

namespace DoodleMail.Desktop.Tests {
	public class HtmlEditorTests
	{
		const int PictureHeight = 10;

		static string AvifFile { get; } = Path.Combine (AppContext.BaseDirectory, "TestData", "animation.avif");

		Window window = null!;
		HtmlEditor editor = null!;
		TextBox next = null!;
		int changes;

		[SetUp]
		public void SetUp ()
		{
			Dispatcher.UIThread.Invoke (() => {
				changes = 0;
				editor = new HtmlEditor { Height = 300 };
				next = new TextBox ();
				editor.ContentChanged += (_, _) => changes++;
				editor.SetDefaultFont ("Inter", 11);
				window = new Window { Width = 600, Height = 400, Content = new StackPanel { Children = { editor, next } } };
				window.Show ();
			});
		}

		[TearDown]
		public void TearDown ()
		{
			Dispatcher.UIThread.Invoke (() => {
				editor.Close ();
				window.Close ();
			});
		}

		async Task<string> HtmlAsync ()
		{
			return (await editor.CaptureAsync ()).Html;
		}

		async Task LoadAsync (string html, params ComposerPicture[] pictures)
		{
			editor.SetHtml (html, pictures);
			await editor.GetTextAsync ();
			editor.FocusEditor ();
			Dispatcher.UIThread.RunJobs ();
		}

		void Type (string text)
		{
			foreach (var character in text) {
				window.KeyTextInput (character.ToString ());
				Dispatcher.UIThread.RunJobs ();
			}
		}

		void Press (PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.None)
		{
			window.KeyPressQwerty (key, modifiers);
			window.KeyReleaseQwerty (key, modifiers);
			Dispatcher.UIThread.RunJobs ();
		}

		void SelectAll ()
		{
			Press (PhysicalKey.A, RawInputModifiers.Control);
		}

		static ComposerPicture Picture (int width, SKEncodedImageFormat format = SKEncodedImageFormat.Png)
		{
			using var bitmap = new SKBitmap (width, PictureHeight);

			bitmap.Erase (SKColors.Red);

			using var data = bitmap.Encode (format, 100);

			return new ComposerPicture (Guid.NewGuid (), "png", data.ToArray (), "picture.png");
		}

		[AvaloniaTest]
		public async Task PlainTextKeepsLinesSpacesAndMarkupCharacters ()
		{
			await LoadAsync ("<b>old</b>");
			editor.SetText ("One <two>\r\n\r\n  Three   four");

			Assert.That ((await editor.GetTextAsync ()).Replace ('\u00a0', ' '), Is.EqualTo ("One <two>\n\n  Three   four"));
			Assert.That (await editor.IsBlankAsync (), Is.False);
			Assert.That (changes, Is.Zero);

			editor.SetText (string.Empty);
			Assert.That (await editor.IsBlankAsync (), Is.True);
		}

		[AvaloniaTest]
		public async Task DraftKeepsFormattingKnownPicturesAndRemoteImages ()
		{
			var picture = Picture (20);

			await LoadAsync ("<p style=\"color: rgb(200, 0, 0)\">Red <b>bold</b></p><script>alert (1)</script>" +
				$"<img src=\"cid:{picture.ContentId}\" alt=\"Known\"><img src=\"cid:missing@example.com\" alt=\"Missing\">" +
				"<img src=\"https://example.com/remote.png\" width=\"40\" height=\"30\" alt=\"Remote\"><a href=\"https://example.com/\">link</a>", picture);

			var content = await editor.CaptureAsync ();

			Assert.That (content.Pictures, Is.EqualTo (new[] { picture }));
			Assert.That (content.Html, Does.Contain ($"src=\"cid:{picture.ContentId}\"").And.Contain ("src=\"https://example.com/remote.png\""));
			Assert.That (content.Html, Does.Contain ("rgb(200, 0, 0)").And.Contain ("<b>bold</b>").And.Contain ("href=\"https://example.com/\""));
			Assert.That (content.Html, Does.Not.Contain ("script").And.Not.Contain ("missing@example.com"));
			Assert.That (content.Text, Does.Contain ("Red bold").And.Contain ("[Known]"));
			Assert.That (changes, Is.Zero);
		}

		[AvaloniaTest]
		public async Task CapturedDraftReopensUnchanged ()
		{
			await LoadAsync ("<h1>Title</h1><div style=\"line-height: 1.5\">Text</div><ul><li>One</li><li>Two</li></ul>" +
				"<blockquote style=\"margin: 4px 0px 4px 20px; font-style: italic\">Quote</blockquote><table><tbody><tr><td>Cell</td></tr></tbody></table>");
			var html = await HtmlAsync ();

			await LoadAsync (html);
			Assert.That (await HtmlAsync (), Is.EqualTo (html));
		}

		[TestCase ("bold", null, "bold")]
		[TestCase ("italic", null, "italic")]
		[TestCase ("underline", null, "underline")]
		[TestCase ("strikeThrough", null, "strike")]
		[TestCase ("subscript", null, "subscript")]
		[TestCase ("superscript", null, "superscript")]
		[TestCase ("insertUnorderedList", null, "bullets")]
		[TestCase ("insertOrderedList", null, "numbering")]
		[TestCase ("justifyLeft", null, "left")]
		[TestCase ("justifyCenter", null, "center")]
		[TestCase ("justifyRight", null, "right")]
		[TestCase ("justifyFull", null, "justify")]
		[TestCase ("fontName", "'Noto Serif',sans-serif", "Noto Serif")]
		[TestCase ("fontSize", 10.5, "10.5")]
		[TestCase ("foreColor", "#C82613", "#c82613")]
		[TestCase ("direction", "rtl", "rtl")]
		[AvaloniaTest]
		public async Task CommandsUpdateTheState (string command, object? value, string expected)
		{
			await LoadAsync ("<div>Text</div>");
			SelectAll ();
			editor.ExecCommand (command, value);

			var state = editor.State!;
			var actual = new List<string?> { state.Align, state.Family, state.Size?.ToString (System.Globalization.CultureInfo.InvariantCulture), state.Color };

			foreach (var (name, active) in new[] { ("bold", state.Bold), ("italic", state.Italic), ("underline", state.Underline), ("strike", state.Strike),
				("subscript", state.Subscript), ("superscript", state.Superscript), ("bullets", state.Bullets), ("numbering", state.Numbering), ("rtl", state.RightToLeft) }) {
				if (active)
					actual.Add (name);
			}

			Assert.That (actual, Does.Contain (expected));
			Assert.That (await editor.GetTextAsync (), Does.Contain ("Text"));
			Assert.That (changes, Is.LessThanOrEqualTo (1));
		}

		[AvaloniaTest]
		public async Task DefaultFontAndColorAreNotPartOfTheMarkup ()
		{
			await LoadAsync ("<div>Text</div>");

			Assert.That (editor.State!.Family, Is.EqualTo ("Inter"));
			Assert.That (editor.State.Size, Is.EqualTo (11));
			Assert.That (editor.State.Empty, Is.True);
			Assert.That (await HtmlAsync (), Is.EqualTo ("<div>Text</div>"));

			SelectAll ();
			Assert.That (editor.State.Empty, Is.False);
			editor.ExecCommand ("foreColor", "#ff0000");
			editor.ExecCommand ("hiliteColor", "#ffff00");
			Assert.That (await HtmlAsync (), Does.Contain ("color"));
			editor.ExecCommand ("foreColor", "inherit");
			editor.ExecCommand ("hiliteColor", "transparent");
			Assert.That (await HtmlAsync (), Is.EqualTo ("<div>Text</div>"));
			editor.ExecCommand ("undo");
			Assert.That (await HtmlAsync (), Does.Contain ("ffff00").Or.Contain ("rgb(255, 255, 0)"));
			editor.ExecCommand ("redo");
			Assert.That (await HtmlAsync (), Is.EqualTo ("<div>Text</div>"));
		}

		[AvaloniaTest]
		public async Task MixedFontsAndSizesAreUnknown ()
		{
			await LoadAsync ("<div>One <span style=\"font-family: Georgia; font-size: 20pt; color: red\">two</span></div>");
			SelectAll ();

			Assert.That (editor.State!.Family, Is.Null);
			Assert.That (editor.State.Size, Is.Null);
			Assert.That (editor.State.Color, Is.Empty);
		}

		[TestCase ("Heading 1", "<h1")]
		[TestCase ("Heading 2", "<h2")]
		[TestCase ("Heading 3", "<h3")]
		[TestCase ("Quote", "<blockquote")]
		[AvaloniaTest]
		public async Task ParagraphStylesReturnToNormal (string style, string markup)
		{
			await LoadAsync ("<div>Text</div>");
			editor.ExecCommand ("style", style);
			Assert.That (await HtmlAsync (), Does.Contain (markup));
			editor.ExecCommand ("style", style);
			Assert.That (await HtmlAsync (), Does.Contain (markup));
			editor.ExecCommand ("style", "Normal");
			Assert.That (await HtmlAsync (), Is.EqualTo ("<div>Text</div>"));
		}

		[AvaloniaTest]
		public async Task LineSpacingAndClearFormatting ()
		{
			await LoadAsync ("<div>One <b>two</b></div>");
			editor.ExecCommand ("lineHeight", "1.5");
			Assert.That (await HtmlAsync (), Does.Contain ("line-height: 1.5"));
			SelectAll ();
			editor.ExecCommand ("style", "Clear formatting");
			Assert.That (await HtmlAsync (), Does.Not.Contain ("<b>"));
			Assert.That (() => editor.ExecCommand ("unknown", "value"), Throws.ArgumentException);
		}

		[AvaloniaTest]
		public async Task ResponseSignatureGoesAboveTheOriginal ()
		{
			editor.SetText ("\r\n\r\nOn Monday, Jeffrey wrote:\r\n> I attached the plan.", response: true);
			editor.SetDefaultSignature (new MailSignature ("First", "<b>First</b>"));

			var text = await editor.GetTextAsync ();

			Assert.That (text, Does.Contain ("First").And.Contain ("On Monday, Jeffrey wrote:\n> I attached the plan."));
			Assert.That (text.IndexOf ("First", StringComparison.Ordinal), Is.LessThan (text.IndexOf ("On Monday", StringComparison.Ordinal)));
			Assert.That (await editor.GetTextAsync (true), Does.Contain ("First").And.Not.Contain ("attached"));

			// Another sender has another signature, unless the user has changed the first one.
			editor.SetDefaultSignature (new MailSignature ("Second", "<i>Second</i>"));
			text = await editor.GetTextAsync ();
			Assert.That (text, Does.Contain ("Second").And.Not.Contain ("First"));
			Assert.That (changes, Is.Zero);

			editor.FocusEditor ();
			Type ("Hello");
			Assert.That (await editor.GetTextAsync (), Does.StartWith ("Hello"));
			Assert.That (changes, Is.EqualTo (5));

			editor.SetDefaultSignature (null);
			Assert.That (await editor.GetTextAsync (), Does.StartWith ("Hello").And.Not.Contain ("Second"));
			Assert.That (changes, Is.EqualTo (5));
		}

		static QuotedMessage Quote (MimeEntity body, ResponseKind kind, string? selection = null, MessagePictures? shown = null)
		{
			using var original = new MimeMessage ([new MailboxAddress ("Jeffrey", "jeffrey@example.test")], [new MailboxAddress ("Me", "me@example.test")], "Plan", body);

			original.Date = new DateTimeOffset (2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
			return QuotedMessage.Create (original, kind, selection, shown, CancellationToken.None)!;
		}

		[AvaloniaTest]
		public async Task SuggestedReplyUsesTheBlankLinesAboveTheSignature ()
		{
			editor.SetResponse (Quote (new TextPart ("plain") { Text = "Original" }, ResponseKind.Reply));
			editor.SetDefaultSignature (new MailSignature ("Work", "<b>Signature</b>"));

			var original = await editor.GetTextAsync ();

			editor.PrependReply ("Thank you!");
			Assert.That (await editor.GetTextAsync (), Is.EqualTo ("Thank you!" + original));

			editor.SetDefaultSignature (new MailSignature ("Home", "<i>New sender</i>"));
			Assert.That (await editor.GetTextAsync (), Does.StartWith ("Thank you!").And.Contain ("New sender").And.Not.Contain ("Signature"));
		}

		[AvaloniaTest]
		public async Task SuggestedReplyPreservesSelectedEditsSignatureAndQuote ()
		{
			editor.SetResponse (Quote (new TextPart ("html") { Text = "<p>Original</p>" }, ResponseKind.Reply));
			editor.SetDefaultSignature (new MailSignature ("Work", "<b>Signature</b>"));
			await editor.GetTextAsync ();
			editor.FocusEditor ();
			Type ("My edits");
			SelectAll ();

			var original = await HtmlAsync ();
			var before = changes;

			editor.PrependReply ("Hello <b>Ada</b>\r\nThanks!");

			Assert.That (await editor.GetTextAsync (), Does.StartWith ("Hello <b>Ada</b>\nThanks!\n\nMy edits").And.Contain ("Signature").And.Contain ("Original"));
			Assert.That (changes, Is.EqualTo (before + 1));
			editor.ExecCommand ("undo");
			Assert.That (await HtmlAsync (), Is.EqualTo (original));
		}

		[AvaloniaTest]
		public async Task ReplyQuotesTheOriginalWithItsDesign ()
		{
			const string html = "<!DOCTYPE html><html><head><style>.box { background-color: rgb(1, 2, 3); color: rgb(250, 251, 252) } .hidden { display: none }</style></head>" +
				"<body><script>alert (1)</script><h2>Plan</h2><div class=\"box\">Meet at <b>nine</b></div><div class=\"hidden\">Hidden</div>" +
				"<table border=\"1\"><tr><td>Cell</td></tr></table><img src=\"https://example.test/track.gif\" width=\"1\" height=\"1\"></body></html>";

			editor.SetResponse (Quote (new TextPart ("html") { Text = html }, ResponseKind.Reply));
			editor.SetDefaultSignature (new MailSignature ("First", "<i>Signature</i>"));

			var content = await editor.CaptureAsync ();

			Assert.That (content.Html, Does.Contain ("<blockquote").And.Contain ("<h2>Plan</h2>").And.Contain ("<b>nine</b>").And.Contain ("<td>Cell</td>"));
			Assert.That (content.Html, Does.Contain ("background-color: #010203; color: #fafbfc").And.Contain ("Jeffrey"));
			Assert.That (content.Html, Does.Not.Contain (">&gt;").And.Not.Contain ("alert").And.Not.Contain ("Hidden").And.Not.Contain ("track.gif"));
			Assert.That (content.Html.IndexOf ("Signature", StringComparison.Ordinal), Is.LessThan (content.Html.IndexOf ("wrote:", StringComparison.Ordinal)));
			Assert.That (content.Doctype, Is.EqualTo ("<!DOCTYPE html>").IgnoreCase);
			// The text alternative for programs without HTML still marks quoted lines.
			Assert.That (content.Text, Does.Contain ("> Meet at nine"));
			Assert.That (await editor.GetTextAsync (true), Does.Contain ("Signature").And.Not.Contain ("nine").And.Not.Contain ("wrote:"));
			Assert.That (changes, Is.Zero);

			editor.FocusEditor ();
			Type ("Hello");
			Assert.That (await editor.GetTextAsync (), Does.StartWith ("Hello"));
		}

		[AvaloniaTest]
		public async Task ForwardCopiesHeadersAndDesignWithoutQuoting ()
		{
			editor.SetResponse (Quote (new TextPart ("html") { Text = "<p>Some <b>bold</b> text</p>" }, ResponseKind.Forward));

			var html = await HtmlAsync ();

			Assert.That (html, Does.Contain ("-----Original Message-----").And.Contain ("From: \"Jeffrey\" &lt;jeffrey@example.test&gt;").And.Contain ("Subject: Plan"));
			Assert.That (html, Does.Contain ("<b>bold</b>").And.Not.Contain ("<blockquote"));
			Assert.That (Quote (new TextPart ("html") { Text = "Text" }, ResponseKind.ForwardAttachment), Is.Null);
		}

		[AvaloniaTest]
		public async Task PlainOriginalsAreQuotedWithoutMarkers ()
		{
			editor.SetResponse (Quote (new TextPart ("plain") { Text = "First <line>\r\nSecond line\r\n" }, ResponseKind.Reply));

			var html = await HtmlAsync ();

			Assert.That (html, Does.Contain ("<blockquote").And.Contain ("First &lt;line&gt;").And.Contain ("Second line"));
			Assert.That (html, Does.Not.Contain (">&gt;"));
			Assert.That (await editor.GetTextAsync (), Does.Contain ("> First <line>\n> Second line"));
		}

		[AvaloniaTest]
		public async Task EmbeddedPicturesOfTheOriginalBecomePartOfTheReply ()
		{
			var first = Picture (30);
			var second = Picture (40, SKEncodedImageFormat.Webp);
			var remote = Picture (50);
			var related = new MultipartRelated {
				new TextPart ("html") {
					Text = "<div style=\"background-image: url('cid:back&amp;1@example.test'); height: 50px\">Text</div><img src=\"cid:first@example.test\" alt=\"First\">" +
						"<img src=\"cid:first@example.test\" alt=\"Again\"><img src=\"https://example.test/remote.png\" width=\"50\" height=\"10\" alt=\"Remote\">"
				},
				new MimePart ("image", "png") { ContentId = "first@example.test", ContentTransferEncoding = ContentEncoding.Base64, Content = new MimeContent (new MemoryStream (first.Bytes)) },
				new MimePart ("image", "webp") { ContentId = "back&1@example.test", ContentTransferEncoding = ContentEncoding.Base64, Content = new MimeContent (new MemoryStream (second.Bytes)) }
			};
			var shown = new MessagePictures (EmbeddedPictures.None, _ => false, (_, _, _) => Task.FromResult (new ReaderImage ("image/png", remote.Bytes)));

			var quoted = Quote (related, ResponseKind.Reply, shown: shown);
			var provider = new ComposerPictureProvider ();

			// The editor displays a picture as soon as the reader has downloaded it, and never downloads one.
			provider.AddOriginal (quoted);
			Assert.That (await RemotePictureHeightAsync (provider), Is.Not.EqualTo (PictureHeight));
			shown.Approve ();
			Assert.That (await RemotePictureHeightAsync (shown), Is.EqualTo (PictureHeight));
			Assert.That (await RemotePictureHeightAsync (provider), Is.EqualTo (PictureHeight));

			editor.SetResponse (quoted);

			var content = await editor.CaptureAsync ();

			Assert.That (content.Pictures, Has.Length.EqualTo (2));
			Assert.That (content.Pictures.Select (picture => picture.Subtype), Is.All.EqualTo ("png"));
			Assert.That (content.Pictures.Select (picture => picture.Bytes), Has.Member (first.Bytes));
			Assert.That (content.Html, Does.Not.Contain ("first@example.test").And.Not.Contain ("back&"));
			Assert.That (content.Html, Does.Contain ("https://example.test/remote.png"));

			foreach (var picture in content.Pictures)
				Assert.That (content.Html, Does.Contain ("cid:" + picture.ContentId));

			// The identity stays the same for each saved draft.
			Assert.That ((await editor.CaptureAsync ()).Html, Is.EqualTo (content.Html));
		}

		static async Task<double> RemotePictureHeightAsync (ResourceProvider provider)
		{
			var viewer = new HtmlViewer { ResourceProvider = provider };
			var window = new Window { Width = 300, Height = 200, Content = new ScrollViewer { Content = viewer } };

			window.Show ();
			await viewer.Load ("<!doctype html><body style='margin:0'><img src='https://example.test/remote.png' style='display:block'>");

			for (int i = 0; i < 200 && viewer.IsLoadingResources; i++)
				await Task.Delay (10);

			Dispatcher.UIThread.RunJobs ();
			Assert.That (viewer.IsLoadingResources, Is.False);

			var height = viewer.DesiredSize.Height;

			window.Close ();
			return height;
		}

		[AvaloniaTest]
		public async Task EditedSignatureStays ()
		{
			editor.SetText (string.Empty);
			editor.SetDefaultSignature (new MailSignature ("First", "<div>First</div>"));
			await editor.GetTextAsync ();
			editor.FocusEditor ();
			Press (PhysicalKey.End, RawInputModifiers.Control);
			Type (" and more");
			editor.SetDefaultSignature (new MailSignature ("Second", "<div>Second</div>"));

			Assert.That (await editor.GetTextAsync (), Does.Contain ("First and more").And.Not.Contain ("Second"));
		}

		[AvaloniaTest]
		public async Task SignaturePicturesAreCaptured ()
		{
			var picture = Picture (30);

			editor.SetDefaultSignature (new MailSignature ("Logo", $"<div>Logo <img src=\"cid:{picture.ContentId}\" alt=\"\"></div>") { Pictures = [picture] });

			var content = await editor.CaptureAsync ();

			Assert.That (content.Pictures, Is.EqualTo (new[] { picture }));
			Assert.That (content.Html, Does.Contain ("cid:" + picture.ContentId));
		}

		[AvaloniaTest]
		public async Task InsertedPictureKeepsItsBytesAndIdentity ()
		{
			var picture = Picture (1600);

			await LoadAsync ("<div>Text</div>");
			Assert.That (await editor.InsertPictureAsync (picture), Is.True);

			var first = await editor.CaptureAsync ();
			var second = await editor.CaptureAsync ();

			Assert.That (first.Pictures, Has.Length.EqualTo (1));
			Assert.That (first.Pictures[0].Bytes, Is.EqualTo (picture.Bytes));
			Assert.That (first.Pictures[0].Subtype, Is.EqualTo ("png"));
			Assert.That (first.Pictures[0].Name, Is.EqualTo ("picture.png"));
			Assert.That (first.Html, Does.Contain ("cid:" + first.Pictures[0].ContentId).And.Contain ("width=\"800\"").And.Contain ("alt=\"Picture\""));
			Assert.That (second.Pictures[0].Key, Is.EqualTo (first.Pictures[0].Key));
			Assert.That (first.Text, Does.Contain ("[Picture]"));
			Assert.That (await editor.InsertPictureAsync (new ComposerPicture (Guid.NewGuid (), "png", [1, 2, 3], null)), Is.False);

			SelectAll ();
			Press (PhysicalKey.Delete);
			Assert.That ((await editor.CaptureAsync ()).Pictures, Is.Empty);
		}

		[AvaloniaTest]
		public async Task PicturesInOtherFormatsAreSentAsPng ()
		{
			var webp = Convert.ToBase64String (Picture (12, SKEncodedImageFormat.Webp).Bytes);
			var svg = Convert.ToBase64String (Encoding.UTF8.GetBytes ("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"30\" height=\"20\">" +
				"<image href=\"https://example.com/remote.png\" width=\"30\" height=\"20\"/><rect width=\"30\" height=\"20\" fill=\"#00ff00\"/></svg>"));

			var avif = Convert.ToBase64String (File.ReadAllBytes (AvifFile));

			await LoadAsync ("<div>Text</div>");
			editor.InsertHtml ($"<img src=\"data:image/webp;base64,{webp}\"><img src=\"data:image/svg+xml;base64,{svg}\"><img src=\"data:image/avif;base64,{avif}\">");

			var pictures = (await editor.CaptureAsync ()).Pictures;

			Assert.That (pictures.Select (picture => picture.Subtype), Is.EqualTo (new[] { "png", "png", "png" }));

			using var bitmap = SKBitmap.Decode (pictures[0].Bytes);
			using var drawing = SKBitmap.Decode (pictures[1].Bytes);
			using var frame = SKBitmap.Decode (pictures[2].Bytes);
			var red = frame.GetPixel (frame.Width / 2, frame.Height / 2);

			// The first picture of the animation is red.
			Assert.That (red.Red > 240 && red.Green < 15 && red.Blue < 15, Is.True);

			Assert.That (bitmap.Width, Is.EqualTo (12));
			Assert.That (drawing.Width, Is.EqualTo (60));
			Assert.That (drawing.GetPixel (30, 20), Is.EqualTo (new SKColor (0, 255, 0)));
		}

		[AvaloniaTest]
		public void InsertedFilesCanBeAvif ()
		{
			using var file = File.OpenRead (AvifFile);
			var picture = PictureConverter.ConvertBitmap (file, "/photos/beach.avif");

			Assert.That (picture.Subtype, Is.EqualTo ("png"));
			Assert.That (picture.Name, Is.EqualTo ("beach.png"));
			Assert.That (PictureConverter.IsAvif (File.ReadAllBytes (AvifFile)), Is.True);
			Assert.That (PictureConverter.IsAvif (picture.Bytes) || PictureConverter.IsAvif ("\0\0\0 ftypheic"u8) || PictureConverter.IsAvif ([]), Is.False);

			using var damaged = new MemoryStream (File.ReadAllBytes (AvifFile)[..100]);

			Assert.Throws<NotSupportedException> (() => PictureConverter.ConvertBitmap (damaged, null));
		}

		[AvaloniaTest]
		public async Task InsertedHtmlLosesRemoteImagesAndScripts ()
		{
			await LoadAsync ("<div style=\"color: blue\">Text</div>");
			SelectAll ();
			editor.InsertHtml ("<style>p { color: red }</style><p>Pasted <img src=\"https://example.com/a.png\" alt=\"logo\"></p><script>alert (1)</script>");

			var html = await HtmlAsync ();

			Assert.That (html, Does.Contain ("Pasted").And.Contain ("logo").And.Contain ("red"));
			Assert.That (html, Does.Not.Contain ("<img").And.Not.Contain ("script").And.Not.Contain (">Text"));

			await LoadAsync ("<div style=\"color: blue\">Text</div>");
			editor.InsertHtml ("<p style=\"color: red\">Pasted</p>", null, merge: true);
			Assert.That (await HtmlAsync (), Does.Contain ("Pasted").And.Contain ("blue").And.Not.Contain ("red"));
			Assert.That (changes, Is.EqualTo (2));
		}

		[AvaloniaTest]
		public async Task LinksCanBeEditedAndRemoved ()
		{
			await LoadAsync ("<div>Text</div>");
			SelectAll ();
			Assert.That (editor.GetLink (), Is.EqualTo (("Text", (string?) null)));
			editor.SetLink ("Home page", new Uri ("https://example.com/a?b=1&c=2"));
			Assert.That (await HtmlAsync (), Does.Contain ("<a href=\"https://example.com/a?b=1&amp;c=2\">Home page</a>"));

			Press (PhysicalKey.Home);
			Press (PhysicalKey.ArrowRight);
			Assert.That (editor.State!.Link, Is.True);
			Assert.That (editor.GetLink (), Is.EqualTo (("Home page", (string?) "https://example.com/a?b=1&c=2")));
			editor.SetLink ("Mail", new Uri ("mailto:friend@example.com"));
			Assert.That (await editor.GetTextAsync (), Is.EqualTo ("Mail <mailto:friend@example.com>"));
			Press (PhysicalKey.Home);
			Press (PhysicalKey.ArrowRight);
			editor.RemoveLink ();
			Assert.That (await HtmlAsync (), Is.EqualTo ("<div>Mail</div>"));
		}

		[AvaloniaTest]
		public async Task TableHasAnEditableFirstCell ()
		{
			await LoadAsync ("<div>Text</div>");
			editor.InsertTable (2, 3);
			editor.InsertText ("Cell");

			var html = await HtmlAsync ();

			Assert.That (html.Split ("<tr").Length - 1, Is.EqualTo (2));
			Assert.That (html.Split ("<td").Length - 1, Is.EqualTo (6));
			Assert.That (html[..html.IndexOf ("</td>", StringComparison.Ordinal)], Does.EndWith ("Cell"));
		}

		[AvaloniaTest]
		public async Task CellsCanBeMergedAndSplitFromTheMenu ()
		{
			await LoadAsync ("<table><tbody><tr><td>One</td><td>Two</td></tr></tbody></table>");

			var menu = await OpenTableMenuAsync ();

			Assert.That (menu.Items.OfType<MenuItem> ().Select (item => item.Header), Is.SupersetOf (new[] {
				"Merge cells", "Unmerge cells", "Split into two columns", "Split into two rows"
			}));
			Assert.That (Entry (menu, "Merge cells").IsEnabled || Entry (menu, "Unmerge cells").IsEnabled, Is.False);
			Choose (menu, "Split into two rows");

			var html = await HtmlAsync ();

			Assert.That (html.Split ("<tr").Length - 1, Is.EqualTo (2));
			Assert.That (html, Does.Contain ("rowspan=\"2\""));

			// A selection of two cells
			await LoadAsync ("<table><tbody><tr><td>One</td><td>Two</td></tr><tr><td>Three</td><td>Four</td></tr></tbody></table>");

			Press (PhysicalKey.ArrowRight);

			for (int i = 0; i < 4; i++)
				Press (PhysicalKey.ArrowRight, RawInputModifiers.Shift);

			menu = await OpenTableMenuAsync ();
			Choose (menu, "Merge cells");
			html = await HtmlAsync ();
			Assert.That (html, Does.Contain ("colspan=\"2\"").And.Contain ("One").And.Contain ("Two"));
			Assert.That (html.Split ("<td").Length - 1, Is.EqualTo (3));

			menu = await OpenTableMenuAsync ();
			Choose (menu, "Unmerge cells");
			Assert.That ((await HtmlAsync ()).Split ("<td").Length - 1, Is.EqualTo (4));
		}

		/// <summary>
		/// Opens the context menu at the caret.
		/// </summary>
		async Task<MenuItem> OpenTableMenuAsync ()
		{
			var view = editor.GetVisualDescendants ().OfType<HyperText.Ui.Avalonia.Editor.HtmlEditor> ().Single ();
			var opened = new TaskCompletionSource<MenuItem> ();
			EventHandler<MenuOpeningEventArgs> report = (_, e) => {
				e.Cancel = true;
				opened.TrySetResult (e.Items.OfType<MenuItem> ().Single (item => item.Header is "Table"));
			};

			view.MenuOpening += report;
			view.RaiseEvent (new ContextRequestedEventArgs ());

			var menu = await opened.Task.WaitAsync (TimeSpan.FromSeconds (10));

			view.MenuOpening -= report;
			return menu;
		}

		static MenuItem Entry (MenuItem menu, string text)
		{
			return menu.Items.OfType<MenuItem> ().Single (item => item.Header is string header && header == text);
		}

		static void Choose (MenuItem menu, string text)
		{
			var item = Entry (menu, text);

			Assert.That (item.IsEnabled, Is.True, text);
			item.RaiseEvent (new RoutedEventArgs (MenuItem.ClickEvent));
			Dispatcher.UIThread.RunJobs ();
		}

		[AvaloniaTest]
		public void MenuUsesTheTextsOfTheApplication ()
		{
			var labels = new MenuLabels ();
			var texts = typeof (MenuLabels).GetProperties ();

			foreach (var text in texts)
				text.SetValue (labels, "not translated");

			MessageMenuLabels.Apply (labels);

			foreach (var text in texts)
				Assert.That (text.GetValue (labels), Is.EqualTo (typeof (Localization.MessageMenu).GetProperty (text.Name)!.GetValue (null)), text.Name);
		}

		[AvaloniaTest]
		public async Task AutomaticFormattingFollowsTheOptions ()
		{
			await LoadAsync ("<div><br></div>");
			editor.SetAutoFormat (true, true, true, true, true, true, false);
			Type ("1st 1/2 a--b ");
			Assert.That (await editor.GetTextAsync (), Does.StartWith ("1st ½ a—b"));
			Assert.That (await HtmlAsync (), Does.Contain ("<sup>st</sup>"));

			await LoadAsync ("<div><br></div>");
			editor.SetAutoFormat (false, false, false, false, false, false, false);
			Type ("* 1st 1/2 a--b www.example.com ");
			Assert.That (await editor.GetTextAsync (), Does.StartWith ("* 1st 1/2 a--b www.example.com"));
			Assert.That (await HtmlAsync (), Does.Contain ("<a href=").And.Not.Contain ("<sup>").And.Not.Contain ("<li>"));
		}

		[AvaloniaTest]
		public async Task EmojiShortcutIsOfferedAndReplaced ()
		{
			var queries = new List<HtmlEmojiQueryEventArgs> ();
			int closed = 0;

			editor.EmojiQuery += (_, e) => queries.Add (e);
			editor.EmojiClosed += (_, _) => closed++;
			editor.SetAutoFormat (false, false, false, false, false, false, true);
			await LoadAsync ("<div><br></div>");
			Type ("Hi :sm");

			Assert.That (queries.Select (query => query.Before), Is.EqualTo (new[] { "Hi :s", "Hi :sm" }));
			Assert.That (queries[1].Caret.X, Is.GreaterThan (queries[0].Caret.X));
			Assert.That (queries[1].Caret.Height, Is.Positive);
			Assert.That (closed, Is.Zero);

			Assert.That (editor.ReplaceBeforeCaret (":other", "🙂"), Is.False);
			Assert.That (editor.ReplaceBeforeCaret (":SM", "🙂"), Is.True);
			Dispatcher.UIThread.RunJobs ();
			Assert.That (closed, Is.EqualTo (1));
			Assert.That (await editor.GetTextAsync (), Is.EqualTo ("Hi 🙂"));

			Type (" :w");
			Press (PhysicalKey.ArrowLeft);
			Assert.That (closed, Is.EqualTo (2));

			editor.SetAutoFormat (false, false, false, false, false, false, false);
			queries.Clear ();
			Press (PhysicalKey.End);
			Type ("a");
			Assert.That (queries, Is.Empty);
		}

		[AvaloniaTest]
		public async Task TabLeavesTheEditorAndCompletesTheLink ()
		{
			await LoadAsync ("<div><br></div>");
			Type ("friend@example.com");
			Press (PhysicalKey.Tab);

			Assert.That (next.IsFocused, Is.True);
			Assert.That (await HtmlAsync (), Does.Contain ("mailto:friend@example.com"));
		}

		[AvaloniaTest]
		public async Task PasteKeyAsksTheOwner ()
		{
			int requests = 0;

			editor.PasteRequested += (_, _) => requests++;
			await window.Clipboard!.SetTextAsync ("clipboard");
			await LoadAsync ("<div>Text</div>");
			Press (PhysicalKey.V, RawInputModifiers.Control);

			Assert.That (requests, Is.EqualTo (1));
			Assert.That (await editor.GetTextAsync (), Is.EqualTo ("Text"));
		}

		[TestCase ("KeepSourceFormatting", "color: red", "blue")]
		[TestCase ("MergeFormatting", "blue", "red")]
		[TestCase ("TextOnly", "plain", "Formatted")]
		[AvaloniaTest]
		public async Task PasteMenuAppliesItsModes (string mode, string expected, string unexpected)
		{
			var menu = new PasteOptionsMenu ();
			var item = new DataTransferItem ();
			var data = new DataTransfer ();
			string? error = null;

			menu.Attach (editor);
			menu.PasteFailed += message => error = message;
			item.Set (DataFormat.Text, "plain");
			item.Set (DataFormat.CreateBytesPlatformFormat ("text/html"), Encoding.UTF8.GetBytes (
				"<html><head><style>p { color: red }</style></head><body><!--StartFragment--><p>Formatted</p><!--EndFragment--></body></html>"));
			data.Add (item);
			await window.Clipboard!.SetDataAsync (data);

			await LoadAsync ("<div style=\"color: blue\">Text</div>");
			if (mode == "KeepSourceFormatting")
				SelectAll ();
			await menu.PasteClipboardAsync (editor, Enum.Parse<HtmlPasteMode> (mode));

			Assert.That (await HtmlAsync (), Does.Contain (expected).And.Not.Contain (unexpected));
			Assert.That (error, Is.Null);
		}

		[AvaloniaTest]
		public async Task ClosedEditorCannotBeCaptured ()
		{
			bool canceled = false;

			editor.SetHtml ("<div>Text</div>");
			editor.Close ();

			try {
				await editor.CaptureAsync ();
			} catch (OperationCanceledException) {
				canceled = true;
			}

			Assert.That (canceled, Is.True);
		}
	}
}
