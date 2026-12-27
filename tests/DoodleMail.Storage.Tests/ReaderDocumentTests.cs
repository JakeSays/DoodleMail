// SPDX-License-Identifier: GPL-3.0-only

using AngleSharp.Html.Parser;
using DoodleMail.Desktop;
using MimeKit;
using MimeKit.Cryptography;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	[TestFixture]
	public class ReaderDocumentTests
	{
		[TestCase ("pgp-signature", "signature.asc", false)]
		[TestCase ("pkcs7-signature", "smime.p7s", true)]
		public void AttachmentListOmitsOnlyTheSignatureOfTheSignedContainer (string subtype, string name, bool nested)
		{
			using var message = new MimeMessage ();
			var file = new MimePart ("application", subtype) { FileName = name };
			var signed = new MultipartSigned {
				new Multipart ("mixed") { new TextPart ("plain") { Text = "Signed body" }, file },
				new MimePart ("application", subtype) { FileName = name }
			};

			signed.ContentType.Parameters["protocol"] = "application/" + subtype;
			message.Body = nested ? new Multipart ("mixed") { signed } : signed;

			var attachments = ReaderAttachment.List (message, CancellationToken.None);
			using var iter = new MimeIterator (message);

			Assert.That (attachments, Has.Count.EqualTo (1));
			Assert.That (iter.MoveTo (attachments[0].PartPath), Is.True);
			Assert.That (iter.Current, Is.SameAs (file));
		}

		[TestCase (false)]
		[TestCase (true)]
		public void OnlyPlainTextPreviewsUseTheDarkTheme (bool plainText)
		{
			var parser = new HtmlParser ();
			var html = plainText ? ReaderDocument.Body ("Message", true) : "<meta name=\"color-scheme\" content=\"light\"><p>Message</p>";
			using var shell = parser.ParseDocument (ReaderDocument.Build (html, new Dictionary<string, ReaderImage> (), plainText, true));
			using var body = parser.ParseDocument (shell.QuerySelector ("iframe")!.GetAttribute ("srcdoc")!);

			Assert.That (body.DocumentElement.ClassList.Contains ("doodlemail-dark"), Is.EqualTo (plainText));
			Assert.That (body.QuerySelector ("meta[name=color-scheme]")!.GetAttribute ("content"), Is.EqualTo (plainText ? "dark" : "light"));
		}

		[Test]
		public void UnsavedRecipientUsesOnlyAnEnabledMessageAccountForCreation ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-recipient-editor-");

			try {
				var book = new AccountBook (root.FullName);
				var account = new MailAccount (Guid.NewGuid (), MailHost.Microsoft365, "one", "imap.example", 993);
				var mailbox = new MailboxAddress ("Ada", "ada@example.test");

				book.Save (account, []);
				Assert.That (RecipientContact.Find (book, account.Id, mailbox).Account, Is.Null);
				book.ApplyContactSync (account.Id, null, [], new ContactSyncBatch (true, [], "cursor"), default);

				var recipient = RecipientContact.Find (book, account.Id, mailbox);
				Assert.That (recipient.Account?.Id, Is.EqualTo (account.Id));
				Assert.That (recipient.Contact, Is.Null);
				Assert.That (recipient.Mailbox, Is.SameAs (mailbox));
				Assert.That (RecipientContact.Find (book, null, mailbox).Account, Is.Null);

				book.SaveLocalContact (new ContactChange ("", [new ContactAddress ("Local Ada", mailbox.Address)]), null);
				recipient = RecipientContact.Find (book, account.Id, mailbox);
				Assert.That (recipient.Account, Is.Null);
				Assert.That (recipient.Contact?.Name, Is.EqualTo ("Local Ada"));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void RecipientPickerSuggestsNamesWithoutChoosingBetweenAddressBooks ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-recipient-picker-");

			try {
				var book = new AccountBook (root.FullName);
				var account = new MailAccount (Guid.NewGuid (), MailHost.Gmail, "one", "imap.example", 993);
				var other = account with { Id = Guid.NewGuid (), Login = "two" };
				var mailbox = new MailboxAddress ("ZOE", "new@example.test");
				var saved = new ContactChange ("provider", [new ContactAddress ("Zoe", "old@example.test"),
					new ContactAddress ("Zoe", "second@example.test")]);
				var local = book.SaveLocalContact (new ContactChange ("", []) { IsDeleted = false, DisplayName = "Zoe" }, null);

				book.SaveLocalContact (new ContactChange ("", [new ContactAddress ("Ada", "ada@example.test")]), null);
				book.Save (account, []);
				book.Save (other, []);
				book.ApplyContactSync (account.Id, null, [], new ContactSyncBatch (true, [saved], "cursor"), default);
				book.ApplyContactSync (other.Id, null, [], new ContactSyncBatch (true, [saved], "other"), default);

				var recipient = RecipientContact.Find (book, account.Id, mailbox);
				var choices = recipient.ListChoices (book);

				Assert.That (recipient.Contact, Is.Null);
				Assert.That (choices.Select (choice => choice.Contact.Name), Is.EqualTo (new[] { "Zoe", "Zoe", "Ada" }));
				Assert.That (choices.Single (choice => choice.Contact.Id == local).Account, Is.Null);
				Assert.That (choices.Single (choice => choice.Matches ("SECOND@")).Account?.Id, Is.EqualTo (account.Id));
				Assert.That (choices.Count (choice => choice.Matches ("zo")), Is.EqualTo (2));
				Assert.That (RecipientContact.Find (book, null, mailbox).ListChoices (book).Select (choice => choice.Contact.Name),
					Is.EqualTo (new[] { "Zoe", "Ada" }));
			} finally {
				root.Delete (true);
			}
		}

		[Test]
		public void RecipientAddressIsAppendedOnceWithoutReorderingTheOpenedCard ()
		{
			string[] saved = ["work@example.test", "home@example.test"];
			var updated = RecipientContact.WithAddress (saved, "new@example.test");

			Assert.That (updated, Is.EqualTo (new[] { "work@example.test", "home@example.test", "new@example.test" }));
			Assert.That (RecipientContact.WithAddress (updated, "NEW@example.test"), Is.EqualTo (updated));
			Assert.That (RecipientContact.WithAddress ([], "new@example.test"), Is.EqualTo (new[] { "new@example.test" }));
		}

		[TestCase ("https://example.test/a?b=1&c=2", "https://example.test/a?b=1&c=2")]
		[TestCase (" mailto:?subject=Hi ", "mailto:?subject=Hi")]
		[TestCase ("file:///C:/test", null)]
		[TestCase ("//example.test", null)]
		[TestCase ("#section", null)]
		[TestCase ("javascript:void(0)", null)]
		[TestCase (null, null)]
		public void OnlyWebAndMailLinksHaveADestination (string? href, string? destination)
		{
			Assert.That (ReaderLink.Destination (href), Is.EqualTo (destination));
		}

		[Test]
		public void MailtoPreparesOnlyEditableFieldsAndDecodesExactlyOnce ()
		{
			using var message = ReaderLink.CreateMessage ("mailto:one+tag@example.test,two@example.test?to=three@example.test&cc=copy@example.test" +
				"&bcc=blind@example.test&subject=C%2B%2B%20%26%20caf%C3%A9&body=One%0D%0ATwo%2520%26three&from=other@example.test&attach=file:///private");

			Assert.That (message.To.Mailboxes.Select (m => m.Address), Is.EqualTo (new[] { "one+tag@example.test", "two@example.test", "three@example.test" }));
			Assert.That (message.Cc.Mailboxes.Single ().Address, Is.EqualTo ("copy@example.test"));
			Assert.That (message.Bcc.Mailboxes.Single ().Address, Is.EqualTo ("blind@example.test"));
			Assert.That (message.Subject, Is.EqualTo ("C++ & caf\u00e9"));
			// MimeKit stores text with the platform line ending, so compare without it.
			Assert.That (message.TextBody?.ReplaceLineEndings ("\n"), Is.EqualTo ("One\nTwo%20&three"));
			Assert.That (message.From, Is.Empty);
			Assert.That (message.Attachments, Is.Empty);
		}

		[TestCase ("mailto:?subject=Hi%0D%0ABcc:other@example.test")]
		[TestCase ("mailto:?cc=user@example.test%0Aother@example.test")]
		public void MailtoRejectsMultilineHeaderFields (string link)
		{
			Assert.Throws<FormatException> (() => ReaderLink.CreateMessage (link));
		}

		[Test]
		public void DraftPreviewEmbedsOnlyKnownContentIds ()
		{
			var parser = new HtmlParser ();
			var images = new Dictionary<string, ReaderImage> { ["cid:photo@example.test"] = new ReaderImage ("image/png", [1, 2, 3]) };
			const string body = "<b>Rich draft</b><img src='cid:photo@example.test'><img src='cid:missing'><img src='https://example.test/remote'>";

			using var shell = parser.ParseDocument (ReaderDocument.Build (body, images, false, false));
			using var draft = parser.ParseDocument (shell.QuerySelector ("iframe")!.GetAttribute ("srcdoc")!);

			Assert.That (draft.QuerySelector ("b")!.TextContent, Is.EqualTo ("Rich draft"));
			Assert.That (draft.QuerySelectorAll ("img").Select (img => img.GetAttribute ("src")),
				Is.EqualTo (new string?[] { "data:image/png;base64,AQID", null, null }));
		}

		[Test]
		public void OnlyApprovedImagesGetSourcesInsideTheSandbox ()
		{
			var parser = new HtmlParser ();
			var key = Guid.NewGuid ().ToString ("N");
			var missing = Guid.NewGuid ().ToString ("N");
			var images = new Dictionary<string, ReaderImage> { [key] = new ReaderImage ("image/png", [1, 2, 3]) };
			var html = $"""
				<img src="{key}" alt="{key}"><img src="{missing}"><img src="https://example.invalid/a" srcset="https://example.invalid/b">
				<a href="https://example.invalid/" target="_self" download ping="https://example.invalid/p">Link</a><p>&lt;/iframe&gt;</p>
				""";

			using var shell = parser.ParseDocument (ReaderDocument.Build (html, images, false, false));
			var frame = shell.QuerySelector ("iframe")!;
			using var message = parser.ParseDocument (frame.GetAttribute ("srcdoc")!);
			var pictures = message.QuerySelectorAll ("img");

			Assert.That (shell.Body!.ChildElementCount, Is.EqualTo (1));
			Assert.That (frame.GetAttribute ("sandbox"), Is.EqualTo ("allow-same-origin"));
			Assert.That (pictures.Select (img => img.GetAttribute ("src")), Is.EqualTo (new string?[] { "data:image/png;base64,AQID", null, null }));
			Assert.That (pictures[0].GetAttribute ("alt"), Is.EqualTo (key));
			Assert.That (message.QuerySelector ("[href],[srcset],[download],[ping]"), Is.Null);
			Assert.That (message.QuerySelector ("p")!.TextContent, Is.EqualTo ("</iframe>"));
			var policy = message.Head!.QuerySelector ("meta[http-equiv=Content-Security-Policy]")!.GetAttribute ("content")!.Split (';', StringSplitOptions.TrimEntries);
			Assert.That (policy, Is.SupersetOf (new[] { "default-src 'none'", "script-src 'none'", "frame-src 'none'", "img-src data:" }));
		}
	}
}
