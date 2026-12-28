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
		/// A sender override applies before ordinary rules, with no synthetic probability or automatic training.
		/// </summary>
		[Test]
		public void JunkPolicyPrecedesRulesAndOnlyAppliesToEnabledAccounts ()
		{
			using var store = new LocalStore (root.FullName);
			var book = new AccountBook (root.FullName);
			var settings = new JunkSettings { Enabled = true, Blocked = ["ADA@example.org"] };
			var junkRule = new MailRule (Guid.NewGuid (), "Review", new RuleCondition.Classification (JunkClassification.Junk),
				new RuleActions (MoveTo: LocalMailbox.Inbox, Flag: true));
			var negative = new MailRule (Guid.NewGuid (), "No low scores", new RuleCondition.Not (new RuleCondition.JunkProbability (null, 50)),
				new RuleActions (MarkRead: true));

			store.Connect ("localhost");
			var junk = (LocalFolder) store.GetFolder (SpecialFolder.Junk)!;

			store.SaveRules ([negative, junkRule]);
			store.SaveJunkSettings (account.Id, settings);
			var first = new RuleExecutor (store, book, account);
			var blocked = first.Deliver ("1", new MemoryStream (Original))!;

			Assert.That (blocked.FilteringError, Is.Null);
			Assert.That (blocked.Plan.FolderId, Is.EqualTo (junk.Id));
			Assert.That (blocked.Plan.SuppressNotification, Is.True);
			Assert.That (blocked.Plan.MatchedRules, Is.Empty);
			Assert.That (blocked.Plan.Verdict, Is.EqualTo (new JunkVerdict (JunkClassification.Junk, null)));
			Assert.That (store.ReadRuleActivity ().Single ().Plan.Verdict, Is.EqualTo (blocked.Plan.Verdict));
			Assert.That (first.Deliver ("1", new MemoryStream (Original)), Is.Null);
			Assert.That (store.ReadPage (mailbox: junk.Id).Single ().EmailId, Is.EqualTo (blocked.Entry.EmailId));
			Assert.That (store.PreviewRules (book, junk.Id, null).Matches.Single ().Plan.MatchedRules, Is.EqualTo (new[] { junkRule.Id }));

			store.SaveJunkSettings (account.Id, settings with { RunRulesOnJunk = true });
			var reviewed = new RuleExecutor (store, book, account).Deliver ("2", new MemoryStream (Original))!;
			var other = new RuleExecutor (store, book, account with { Id = Guid.NewGuid () }).Deliver ("1", new MemoryStream (Original))!;

			Assert.That (reviewed.Plan.FolderId, Is.EqualTo (LocalMailbox.Inbox));
			Assert.That (reviewed.Plan.Flags, Is.EqualTo (MessageFlags.Flagged));
			Assert.That (reviewed.Plan.SuppressNotification, Is.True);
			Assert.That (other.Plan.Verdict, Is.Null);
			Assert.That (other.Plan.Flags, Is.EqualTo (MessageFlags.None));
			Assert.That (other.Plan.SuppressNotification, Is.False);
			Assert.That (store.GetJunkTrainingCounts (), Is.EqualTo ((0, 0)));
		}

		/// <summary>
		/// Explicit feedback from imports survives restart, is shared across accounts and can be corrected via a copy.
		/// </summary>
		[Test]
		public void SharedTrainingUsesDistinctArchiveIdsAndReversesCorrections ()
		{
			var book = new AccountBook (root.FullName);
			var other = account with { Id = Guid.NewGuid () };
			var spam = "From: ada@example.org\r\nSubject: Prize\r\n\r\njackpot winner reward"u8.ToArray ();
			var good = "Subject: Planning\r\n\r\nproject meeting minutes schedule"u8.ToArray ();
			long copy = 0;
			long junk;

			using (var store = new LocalStore (root.FullName)) {
				store.Connect ("localhost");
				var inbox = store.GetFolder (LocalMailbox.Inbox);
				var settings = new JunkSettings { Enabled = true };

				junk = ((LocalFolder) store.GetFolder (SpecialFolder.Junk)!).Id;
				store.SaveJunkSettings (account.Id, settings);
				store.SaveJunkSettings (other.Id, settings);

				for (int i = 0; i < 3; i++) {
					var row = inbox.Import (new MemoryStream (spam));
					var legitimate = inbox.Import (new MemoryStream (good));

					copy = inbox.CopyTo (row.Uid, inbox);
					store.ReportJunk (inbox.Id, row.Uid, true);
					store.ReportJunk (inbox.Id, legitimate.Uid, false);
				}
				store.ReportJunk (junk, store.ReadPage (mailbox: junk).First ().Uid, true);
				Assert.That (store.GetJunkTrainingCounts (), Is.EqualTo ((3, 3)));
			}

			using var reopened = new LocalStore (root.FullName);
			var engine = new RuleExecutor (reopened, book, other);
			var delivered = engine.Deliver ("1", new MemoryStream (spam))!;
			var condition = new RuleCondition.JunkProbability (99, null);
			var rule = new MailRule (Guid.NewGuid (), "High score", condition, new RuleActions (Flag: true));

			Assert.That (delivered.Plan.FolderId, Is.EqualTo (junk), delivered.FilteringError);
			Assert.That (delivered.Plan.Verdict!.Probability, Is.GreaterThanOrEqualTo (0.99));
			Assert.That (engine.Deliver ("2", new MemoryStream (good))!.Plan.Verdict!.Classification, Is.EqualTo (JunkClassification.NotJunk));
			Assert.That (reopened.PreviewRules (book, junk, null, rule).Matches.Single ().EmailId, Is.EqualTo (delivered.Entry.EmailId));
			Assert.That (reopened.GetJunkTrainingCounts (), Is.EqualTo ((3, 3)));

			reopened.SaveJunkSettings (account.Id, new JunkSettings { Enabled = true, Trusted = ["ada@example.org"] });
			var trusted = new RuleExecutor (reopened, book, account).Deliver ("1", new MemoryStream (spam))!;

			Assert.That (trusted.Plan.Verdict, Is.EqualTo (new JunkVerdict (JunkClassification.NotJunk, null)));
			reopened.ReportJunk (LocalMailbox.Inbox, copy, false);
			reopened.ReportJunk (LocalMailbox.Inbox, copy, false);
			Assert.That (reopened.GetJunkTrainingCounts (), Is.EqualTo ((2, 4)));
			Assert.That (new RuleExecutor (reopened, book, other).Deliver ("3", new MemoryStream (spam))!.Plan.Verdict!.Classification,
				Is.EqualTo (JunkClassification.Unknown));
			Assert.That (reopened.ReportJunk (junk, delivered.Entry.Uid, false), Is.EqualTo (LocalMailbox.Inbox));
			Assert.That (reopened.ReadPage ().Any (row => row.EmailId == delivered.Entry.EmailId), Is.True);
		}

		/// <summary>
		/// Spam headers and display names cannot supply verdicts, and failed filing rolls back training.
		/// </summary>
		[Test]
		public void ColdStartIgnoresSpamHeadersAndFailedFeedback ()
		{
			using var store = new LocalStore (root.FullName);
			var settings = new JunkSettings { Enabled = true, Blocked = ["ada@example.org"] };
			using var raw = new MemoryStream ("From: \"ada@example.org\" <someone@example.org>\r\nX-Spam-Flag: YES\r\n\r\nBody"u8.ToArray ());

			Assert.Throws<ArgumentException> (() => store.SaveJunkSettings (account.Id, settings with { Trusted = ["ADA@example.org"] }));
			store.SaveJunkSettings (account.Id, settings);
			var delivered = new RuleExecutor (store, new AccountBook (root.FullName), account).Deliver ("1", raw)!;

			Assert.That (delivered.Plan.Verdict, Is.EqualTo (new JunkVerdict (JunkClassification.Unknown, null)));
			Assert.That (delivered.Plan.FolderId, Is.EqualTo (LocalMailbox.Inbox));
			Execute ("archive.db", "CREATE TRIGGER reject_move BEFORE INSERT ON memberships BEGIN SELECT RAISE(ABORT, 'failed move'); END;");
			Assert.Throws<SqliteException> (() => store.ReportJunk (LocalMailbox.Inbox, delivered.Entry.Uid, true));
			Assert.That (store.GetJunkTrainingCounts (), Is.EqualTo ((0, 0)));
			Assert.That (store.ReadPage ().Single ().EmailId, Is.EqualTo (delivered.Entry.EmailId));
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
			Execute ("archive.db", "DROP TABLE rule_activity; DROP TABLE mail_rules; DROP INDEX pop_email; ALTER TABLE pop_receipts DROP COLUMN email; PRAGMA user_version=10;");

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
			Assert.That (reopened.ReadRuleActivity (), Is.Empty);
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
			source.Position = 0;
			Assert.That (executor.Deliver ("1", source), Is.Null);

			using var reopened = new LocalStore (root.FullName);
			var log = reopened.ReadRuleActivity ().Single ();

			Assert.That (log.EmailId, Is.EqualTo (row.EmailId));
			Assert.That (log.Trigger, Is.EqualTo (RuleTrigger.Delivery));
			Assert.That (log.Source, Is.EqualTo (LocalMailbox.Inbox));
			Assert.That (log.Plan.MatchedRules, Is.EqualTo (result.Plan.MatchedRules));
			Assert.That (log.Plan.FolderId, Is.EqualTo (target));
			Assert.That (log.Plan.CopyTo, Is.EqualTo (new[] { copy }));
			Assert.That (log.Plan.Flags, Is.EqualTo (MessageFlags.Seen | MessageFlags.Flagged));
			Assert.That (log.Plan.SuppressNotification, Is.True);
			Assert.That (log.Failed, Is.False);
		}

		/// <summary>
		/// Preview uses the recorded account, saved triggers and original flags. Only selected UIDs are filed.
		/// </summary>
		[Test]
		public void ManualRulesOnlyApplyToSelectedDownloadsInScope ()
		{
			using var store = new LocalStore (root.FullName);
			var book = new AccountBook (root.FullName);
			var other = Guid.NewGuid ();
			var receipts = store.CreateFolder ("Receipts");
			var copies = store.CreateFolder ("Copies");
			var condition = new RuleCondition.Not (new RuleCondition.HasFlag (MessageFlags.Seen));
			var mark = new MailRule (Guid.NewGuid (), "Mark", condition, new RuleActions (MarkRead: true));
			var move = new MailRule (Guid.NewGuid (), "File", condition, new RuleActions (receipts.Id, Flag: true) { CopyTo = [copies.Id] }) {
				AccountId = account.Id, Triggers = RuleTrigger.Manual
			};
			var first = store.ImportPop (account.Id, "1", new MemoryStream (Original))!;
			var second = store.ImportPop (account.Id, "2", new MemoryStream (Original))!;
			var third = store.ImportPop (other, "1", new MemoryStream (Original))!;

			var imported = store.Import (new MemoryStream (Original));

			store.SaveRules ([move with { Id = Guid.NewGuid (), Triggers = RuleTrigger.Delivery },
				move with { Id = Guid.NewGuid (), Enabled = false }, mark, move]);

			var all = store.PreviewRules (book, LocalMailbox.Inbox, null);
			var scoped = store.PreviewRules (book, LocalMailbox.Inbox, account.Id);
			var selected = store.PreviewSelectedRules (book, LocalMailbox.Inbox, [third.Uid, first.Uid, imported.Uid, first.Uid]);

			Assert.That (store.PreviewSelectedRules (book, LocalMailbox.Inbox, []).Examined, Is.Zero);
			Assert.That (selected.Examined, Is.EqualTo (2));
			Assert.That (selected.Matches.Select (item => item.Uid), Is.EqualTo (new[] { third.Uid, first.Uid }));
			Assert.That (selected.Matches[0].Plan.MatchedRules, Is.EqualTo (new[] { mark.Id }));
			Assert.That (selected.Matches[1].Plan.MatchedRules, Is.EqualTo (new[] { mark.Id, move.Id }));
			Assert.Throws<ArgumentException> (() => selected.Apply ([first.Uid, second.Uid]));
			Assert.That (all.Examined, Is.EqualTo (3));
			Assert.That (all.Matches.Single (item => item.Uid == third.Uid).Plan.MatchedRules, Is.EqualTo (new[] { mark.Id }));
			Assert.That (scoped.Matches.Select (item => item.Uid), Is.EqualTo (new[] { second.Uid, first.Uid }));
			Assert.That (scoped.Matches[0].Plan.MatchedRules, Is.EqualTo (new[] { mark.Id, move.Id }));
			Assert.That (store.ReadPage (), Has.Count.EqualTo (4));
			Assert.That (store.ReadPage ().Single (row => row.Uid == first.Uid).Unread, Is.True);
			Assert.Throws<ArgumentException> (() => scoped.Apply ([first.Uid, third.Uid]));
			Assert.That (store.ReadRuleActivity (), Is.Empty);
			Assert.That (scoped.Apply ([first.Uid]), Is.EquivalentTo (new[] { LocalMailbox.Inbox, receipts.Id, copies.Id }));
			Assert.That (store.ReadRuleActivity (other), Is.Empty);
			Assert.That (store.ReadRuleActivity (emailId: second.EmailId), Is.Empty);
			var log = store.ReadRuleActivity (account.Id, first.EmailId).Single ();

			Assert.That (log.Trigger, Is.EqualTo (RuleTrigger.Manual));
			Assert.That (log.Plan.MatchedRules, Is.EqualTo (new[] { mark.Id, move.Id }));
			Assert.That (log.Plan.FolderId, Is.EqualTo (receipts.Id));
			Assert.That (store.ReadPage (), Has.Count.EqualTo (3));
			Assert.That (store.ReadPage ().Single (row => row.Uid == second.Uid).Unread, Is.True);

			foreach (var folder in new[] { receipts.Id, copies.Id }) {
				var row = store.ReadPage (mailbox: folder).Single ();

				Assert.That (row.EmailId, Is.EqualTo (first.EmailId));
				Assert.That (row.Flagged, Is.True);
				Assert.That (row.Unread, Is.False);
				Assert.That (store.GetReceivingAccount (row.EmailId), Is.EqualTo (account.Id));
			}
		}

		/// <summary>
		/// A test can inspect a disabled delivery rule with contact and identity conditions but cannot apply it.
		/// </summary>
		[Test]
		public void DraftPreviewCannotWriteOrReplaceSavedRules ()
		{
			using var store = new LocalStore (root.FullName);
			var book = new AccountBook (root.FullName);
			var row = store.ImportPop (account.Id, "1", new MemoryStream (Original))!;
			var when = new RuleCondition.Group (false, [new RuleCondition.AddressedToMe (), new RuleCondition.Contact (Guid.Empty)]);
			var draft = new MailRule (Guid.NewGuid (), "Test", when, new RuleActions (MarkRead: true)) {
				Enabled = false, Triggers = RuleTrigger.Delivery
			};

			book.Save (account, [1]);
			book.SaveLocalContact (new ContactChange (string.Empty, [new ContactAddress ("Ada", "ada@example.org")]) { DisplayName = "Ada" }, null);

			var preview = store.PreviewRules (book, LocalMailbox.Inbox, account.Id, draft);

			Assert.That (preview.Matches.Single ().Plan.Flags, Is.EqualTo (MessageFlags.Seen));
			Assert.Throws<InvalidOperationException> (() => preview.Apply ([row.Uid]));
			Assert.That (store.LoadRules (), Is.Empty);
			Assert.That (store.ReadPage ().Single ().Unread, Is.True);
		}

		/// <summary>
		/// A stale flag or deleted destination rolls back even earlier matches and copy allocations.
		/// </summary>
		[Test]
		public void ManualRunsRejectStaleDecisionsWithoutPartialChanges ()
		{
			using var store = new LocalStore (root.FullName);
			var book = new AccountBook (root.FullName);
			var first = store.ImportPop (account.Id, "1", new MemoryStream (Original))!;
			var second = store.ImportPop (account.Id, "2", new MemoryStream (Original))!;
			var folder = store.CreateFolder ("Old");
			var actions = new RuleActions (LocalMailbox.Sent, Flag: true) { CopyTo = [folder.Id] };

			store.Connect ("localhost");
			store.SaveRules ([new MailRule (Guid.NewGuid (), "File", new RuleCondition.AllMessages (), actions)]);
			var preview = store.PreviewRules (book, LocalMailbox.Inbox, null);

			store.MarkInboxRead (first.Uid);
			Assert.Throws<InvalidOperationException> (() => preview.Apply ([second.Uid, first.Uid]));
			Assert.That (store.ReadPage (mailbox: folder.Id), Is.Empty);
			Assert.That (store.ReadPage (mailbox: LocalMailbox.Sent), Is.Empty);
			folder.Delete ();
			var replacement = store.CreateFolder ("Old");

			Assert.Throws<FolderNotFoundException> (() => preview.Apply ([second.Uid]));
			Assert.That (store.ReadPage (mailbox: replacement.Id), Is.Empty);
			Assert.That (store.ReadPage (mailbox: LocalMailbox.Sent), Is.Empty);
			Assert.That (store.ReadPage (), Has.Count.EqualTo (2));
			Assert.That (store.ReadPage ().Any (item => item.Flagged), Is.False);
			Assert.That (store.ReadRuleActivity (), Is.Empty);
		}

		/// <summary>
		/// New entries evict the oldest decision across accounts. The last membership owns the history.
		/// </summary>
		[Test]
		public void RuleHistoryIsBoundedAndFollowsTheArchivedMessage ()
		{
			using var store = new LocalStore (root.FullName);
			var actions = new RuleActions (Flag: true) { CopyTo = [LocalMailbox.Sent] };
			var rule = new MailRule (Guid.NewGuid (), "Flag", new RuleCondition.AllMessages (), actions);
			var book = new AccountBook (root.FullName);

			store.SaveRules ([rule]);
			var first = new RuleExecutor (store, book, account).Deliver ("1", new MemoryStream (Original))!.Entry;

			Execute ("archive.db", """
				WITH RECURSIVE numbers(n) AS (VALUES(1) UNION ALL SELECT n+1 FROM numbers WHERE n<499)
				INSERT INTO rule_activity(email,recorded,trigger_kind,source,original_flags,plan,failed)
				SELECT email,n,trigger_kind,source,original_flags,plan,failed FROM rule_activity CROSS JOIN numbers;
				""");

			var other = account with { Id = Guid.NewGuid () };
			var last = new RuleExecutor (store, book, other).Deliver ("1", new MemoryStream (Original))!.Entry;
			var entries = store.ReadRuleActivity ();

			Assert.That (entries, Has.Length.EqualTo (500));
			Assert.That (entries[0].EmailId, Is.EqualTo (last.EmailId));
			Assert.That (entries[^1].Recorded.UtcTicks, Is.EqualTo (1));
			Assert.That (store.ReadRuleActivity (account.Id), Has.Length.EqualTo (499));
			store.GetFolder (LocalMailbox.Inbox).Delete (first.Uid);
			Assert.That (store.ReadRuleActivity (emailId: first.EmailId), Has.Length.EqualTo (499));
			var copy = store.ReadPage (mailbox: LocalMailbox.Sent).Single (row => row.EmailId == first.EmailId);

			store.GetFolder (LocalMailbox.Sent).Delete (copy.Uid);
			Assert.That (store.ReadRuleActivity ().Single ().EmailId, Is.EqualTo (last.EmailId));
			Assert.That (store.GetPopReceipts (account.Id), Does.Contain ("1"));
		}

		/// <summary>
		/// Copying back to the source retains its UID, and no-op runs report no folder changes.
		/// </summary>
		[Test]
		public void RetainedSourcesAreNotDuplicatedOrReportedAsChanges ()
		{
			using var store = new LocalStore (root.FullName);
			var book = new AccountBook (root.FullName);
			var row = store.ImportPop (account.Id, "1", new MemoryStream (Original))!;
			var actions = new RuleActions (LocalMailbox.Sent) { CopyTo = [LocalMailbox.Inbox] };
			var rule = new MailRule (Guid.NewGuid (), "Keep", new RuleCondition.AllMessages (), actions);

			store.SaveRules ([rule]);
			Assert.That (store.PreviewRules (book, LocalMailbox.Inbox, null).Apply ([row.Uid]), Is.EquivalentTo (new[] { LocalMailbox.Sent }));
			Assert.That (store.ReadPage ().Single ().Uid, Is.EqualTo (row.Uid));
			store.SaveRules ([rule with { Actions = new RuleActions (Flag: false) }]);
			Assert.That (store.PreviewRules (book, LocalMailbox.Inbox, null).Apply ([row.Uid]), Is.Empty);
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
			var fallback = store.ReadRuleActivity ().Single ();

			Assert.That (fallback.Failed, Is.True);
			Assert.That (fallback.Plan.FolderId, Is.EqualTo (LocalMailbox.Inbox));
			Assert.That (fallback.Plan.MatchedRules, Is.Empty);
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
			Assert.That (store.ReadRuleActivity (), Is.Empty);
			Assert.That (root.GetFiles ("*", SearchOption.AllDirectories).Where (file => file.Extension is ".eml" or ".tmp"), Is.Empty);
			Execute ("archive.db", "DROP TRIGGER fail_copy");
			source.Position = 0;
			Assert.That (executor.Deliver ("1", source)!.Entry.Uid, Is.EqualTo (1));
			Assert.That (store.ReadPage (mailbox: folder.Id), Has.Count.EqualTo (1));
		}
	}
}
