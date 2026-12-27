// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Storage;
using MailKit;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	/// <summary>
	/// Exercises delivery against a real local archive without relying on a POP3 server.
	/// </summary>
	public class PopDeliveryTests
	{
		static readonly byte[] Original = "From: Ada <ada@example.org>\r\nTo: me@example.org\r\nSubject: Invoice\r\n\r\nUnchanged"u8.ToArray ();
		readonly MailAccount account = new MailAccount (Guid.NewGuid (), MailHost.Pop3, "me@example.org", "pop.example.org", 995);
		DirectoryInfo root = null!;

		/// <summary>
		/// Creates an independent archive directory for each test.
		/// </summary>
		[SetUp]
		public void SetUp ()
		{
			root = Directory.CreateTempSubdirectory ("doodlemail-pop-");
		}

		/// <summary>
		/// Removes only this test's local archive.
		/// </summary>
		[TearDown]
		public void TearDown ()
		{
			root.Delete (true);
		}

		void Execute (string database, string sql)
		{
			using var db = new SqliteConnection ($"Data Source={Path.Combine (root.FullName, database)};Pooling=False");
			using var cmd = db.CreateCommand ();

			db.Open ();
			db.CreateCollation ("BIRCH_NOCASE", StringComparer.OrdinalIgnoreCase.Compare);
			cmd.CommandText = sql;
			cmd.ExecuteNonQuery ();
		}

		/// <summary>
		/// Legacy receipts still prevent downloads but cannot establish the original receiving account.
		/// </summary>
		[Test]
		public void UpgradesWithoutGuessingProvenanceOrLosingDownloadPreferences ()
		{
			var book = new AccountBook (root.FullName);
			using var source = new MemoryStream (Original);
			Guid id;

			book.Save (account, [1]);
			using (var store = new LocalStore (root.FullName))
				id = store.ImportPop (account.Id, "old", source)!.EmailId;

			Execute ("accounts.db", "ALTER TABLE options DROP COLUMN auto_download_pop; PRAGMA user_version=8;");
			Execute ("archive.db", "DROP TABLE mail_rules; DROP INDEX pop_email; ALTER TABLE pop_receipts DROP COLUMN email; PRAGMA user_version=10;");

			using var reopened = new LocalStore (root.FullName);
			var executor = new RuleExecutor (reopened, book, account);

			Assert.That (book.List ().Single ().AutoDownloadPop, Is.True);
			book.UpdateSettings (account with { AutoDownloadPop = false }, null, null, false);
			Assert.That (new AccountBook (root.FullName).List ().Single ().AutoDownloadPop, Is.False);
			Assert.That (reopened.GetReceivingAccount (id), Is.Null);
			source.Position = 0;
			Assert.That (executor.Deliver ("old", source), Is.Null);
			source.Position = 0;
			var added = executor.Deliver ("new", source)!;

			Assert.That (added.Entry.Unread, Is.True);
			Assert.That (reopened.GetReceivingAccount (added.Entry.EmailId), Is.EqualTo (account.Id));
			reopened.GetFolder (LocalMailbox.Inbox).Delete (added.Entry.Uid);
			Assert.That (reopened.GetPopReceipts (account.Id), Does.Contain ("new"));
		}

		/// <summary>
		/// A persisted nested rule resolves contact links, identities and renamed folders and files one shared MIME file.
		/// </summary>
		[Test]
		public void OrderedRulesSurviveRestartAndFileIndependentMemberships ()
		{
			var book = new AccountBook (root.FullName);
			var person = book.SaveLocalContact (new ContactChange ("", [new ContactAddress ("Ada", "other@example.org"),
				new ContactAddress ("Ada", "ada@example.org")]) { DisplayName = "Ada" }, null);
			var category = new ContactGroup (Guid.Empty, "local:1", "Customers", true) { Members = [new ContactGroupMember (person)] };
			var condition = new RuleCondition.Group (false, [new RuleCondition.AddressedToMe (), new RuleCondition.Contact (Guid.Empty, category.Key)]);
			var flag = new MailRule (Guid.NewGuid (), "Customers", condition, new RuleActions (Flag: true)) { AccountId = account.Id };
			long target, copy;

			book.SaveContactGroup (null, category, null);

			using (var store = new LocalStore (root.FullName)) {
				store.Connect ("localhost");
				var receipts = store.CreateFolder ("Receipts");
				var folder = store.CreateFolder ("Copies");
				var move = new MailRule (Guid.NewGuid (), "Invoices", new RuleCondition.AllMessages (),
					new RuleActions (receipts.Id, MarkRead: true, SuppressNotification: true) { CopyTo = [folder.Id, receipts.Id] }) {
					Except = new RuleCondition.Not (new RuleCondition.Text (RuleField.Subject, RuleComparison.Is, "Invoice")),
					AccountId = account.Id, Triggers = RuleTrigger.Delivery
				};

				target = receipts.Id;
				copy = folder.Id;
				store.SaveRules ([flag, move]);
				Assert.Throws<ArgumentException> (() => store.SaveRules ([flag, flag]));
				receipts.Rename (folder, "Invoices");
			}

			using var archive = new LocalStore (root.FullName);
			using var source = new MemoryStream (Original);
			var executor = new RuleExecutor (archive, book, account);
			var result = executor.Deliver ("1", source)!;
			var row = archive.ReadPage (mailbox: target).Single ();
			var other = archive.ReadPage (mailbox: copy).Single ();

			Assert.That (result.FilteringError, Is.Null);
			Assert.That (result.Plan.MatchedRules, Is.EqualTo (archive.LoadRules ().Select (rule => rule.Id)));
			Assert.That (result.Plan.SuppressNotification, Is.True);
			Assert.That (archive.ReadPage (), Is.Empty);
			Assert.That (row.EmailId, Is.EqualTo (other.EmailId));
			Assert.That (row.Flagged && other.Flagged, Is.True);
			Assert.That (row.Unread || other.Unread, Is.False);
			Assert.That (root.GetFiles ("*.eml", SearchOption.AllDirectories), Has.Length.EqualTo (1));
			using var raw = archive.OpenMessage (row.EmailId);
			using var bytes = new MemoryStream ();

			raw.CopyTo (bytes);
			Assert.That (bytes.ToArray (), Is.EqualTo (Original));
			archive.GetFolder (copy).SetUnread (other.Uid, true);
			Assert.That (archive.ReadPage (mailbox: target).Single ().Unread, Is.False);
			archive.GetFolder (copy).MoveTo (other.Uid, archive.GetFolder (LocalMailbox.Inbox));
			Assert.That (archive.GetReceivingAccount (archive.ReadPage ().Single ().EmailId), Is.EqualTo (account.Id));

			var second = new RuleExecutor (archive, book, account with { Id = Guid.NewGuid () });
			source.Position = 0;
			Assert.That (second.Deliver ("1", source)!.Plan.MatchedRules, Is.Empty);
		}

		/// <summary>
		/// A missing copy destination discards the entire plan without losing the message or silencing its alert.
		/// </summary>
		[Test]
		public void DeletedDestinationFallsBackToUnreadInboxWithWarning ()
		{
			using var store = new LocalStore (root.FullName);
			using var source = new MemoryStream (Original);

			store.Connect ("localhost");
			var folder = store.CreateFolder ("Old");
			var actions = new RuleActions (LocalMailbox.Sent, true, true, true) { CopyTo = [folder.Id] };

			store.SaveRules ([new MailRule (Guid.NewGuid (), "Move", new RuleCondition.AllMessages (), actions)]);
			var executor = new RuleExecutor (store, new AccountBook (root.FullName), account);
			folder.Delete ();
			store.CreateFolder ("Old");
			var result = executor.Deliver ("1", source)!;

			Assert.That (result.FilteringError, Is.Not.Empty);
			Assert.That (result.Plan.SuppressNotification, Is.False);
			Assert.That (store.ReadPage ().Single ().Unread, Is.True);
			Assert.That (result.Entry.Flagged, Is.False);
			Assert.That (store.ReadPage (mailbox: LocalMailbox.Sent), Is.Empty);
			Assert.That (store.GetPopReceipts (account.Id), Does.Contain ("1"));
		}

		/// <summary>
		/// A write failure on the last copy rolls back the primary, UID allocation and receipt so a retry can succeed.
		/// </summary>
		[Test]
		public void FailedCopyRollsBackWholeDelivery ()
		{
			using var store = new LocalStore (root.FullName);
			using var source = new MemoryStream (Original);
			var folder = store.CreateFolder ("Copies");
			var actions = new RuleActions () { CopyTo = [folder.Id] };

			store.SaveRules ([new MailRule (Guid.NewGuid (), "Copy", new RuleCondition.AllMessages (), actions)]);
			Execute ("archive.db", $"""
				CREATE TRIGGER fail_copy BEFORE INSERT ON memberships WHEN NEW.mailbox={folder.Id}
				BEGIN SELECT RAISE(ABORT,'Copy failed'); END;
				""");

			var executor = new RuleExecutor (store, new AccountBook (root.FullName), account);

			Assert.Throws<SqliteException> (() => executor.Deliver ("1", source));
			Assert.That (store.ReadPage (), Is.Empty);
			Assert.That (store.GetPopReceipts (account.Id), Is.Empty);
			Assert.That (root.GetFiles ("*", SearchOption.AllDirectories).Where (file => file.Extension is ".eml" or ".tmp"), Is.Empty);
			Execute ("archive.db", "DROP TRIGGER fail_copy");
			source.Position = 0;
			Assert.That (executor.Deliver ("1", source)!.Entry.Uid, Is.EqualTo (1));
			Assert.That (store.ReadPage (mailbox: folder.Id), Has.Count.EqualTo (1));
		}
	}
}
