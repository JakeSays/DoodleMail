// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Desktop;
using MimeKit;
using MimeKit.Cryptography;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	[TestFixture]
	public class ReaderDocumentTests
	{
		/// <summary>
		/// The attachment list and archive search agree on visible files, but only the reader invents save names.
		/// </summary>
		[Test]
		public void AttachmentListAndSearchDistinguishBodyResourcesFilesAndUnnamedMessages ()
		{
			var root = Directory.CreateTempSubdirectory ();

			try {
				using var store = new LocalStore (root.FullName);
				var folder = store.GetFolder (LocalMailbox.Inbox);
				using var message = new MimeMessage ();
				var html = new TextPart ("html") { Text = "<img src='cid:logo@example.org'>" };
				var related = new MultipartRelated {
					new MimePart ("image", "png") { FileName = "logo.png", ContentId = "logo@example.org", IsAttachment = true }, html
				};
				var photo = new MimePart ("image", "jpeg") {
					ContentDisposition = new ContentDisposition ("inline") { FileName = "photo.jpg" }, ContentId = "photo@example.org"
				};
				var pdf = new MimePart ("application", "pdf");
				var alternative = new MultipartAlternative { new TextPart ("plain") { Text = "body" }, related };
				var attached = new MessagePart { Message = new MimeMessage { Body = new MimePart ("application", "zip") { FileName = "nested.zip" } } };
				var mixed = new Multipart ("mixed") { alternative, photo, pdf, new MimePart ("application", "zip"), attached };
				using var stream = new MemoryStream ();

				html.ContentId = "root@example.org";
				related.ContentType.Parameters["start"] = "<root@example.org>";
				alternative[0].ContentType.Name = "body.txt";
				pdf.ContentType.Name = "invoice.pdf";
				message.Body = mixed;
				message.WriteTo (stream);
				stream.Position = 0;

				var row = folder.Import (stream);
				var files = ReaderAttachment.List (message, default);
				using var iter = new MimeIterator (message);

				Assert.That (files.Select (file => file.Name), Is.EqualTo (new[] { "photo.jpg", "invoice.pdf", "Attachment", "Attached message.eml" }));
				Assert.That (iter.MoveTo (files[0].PartPath), Is.True);
				Assert.That (iter.Current, Is.SameAs (photo));
				Assert.That (row.HasAttachments, Is.True);
				store.UpdateSearchIndex (false, default);
				Directory.Move (Path.Combine (root.FullName, "messages"), Path.Combine (root.FullName, "offline"));

				var include = MailSearchPlan.Parse ("has:attachment attachment:photo ext:pdf mimetype:image/png mimetype:message/rfc822", SearchSyntax.Gmail);
				var exclude = MailSearchPlan.Parse ("filename:(logo OR body OR nested OR Attachment) OR ext:eml", SearchSyntax.Outlook);

				Assert.That (folder.Query (include, MailSortField.Index, false, FolderFilter.All, default), Is.EqualTo (new[] { row.Uid }));
				Assert.That (folder.Query (exclude, MailSortField.Index, false, FolderFilter.All, default), Is.Empty);
			} finally {
				root.Delete (true);
			}
		}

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
	}
}
