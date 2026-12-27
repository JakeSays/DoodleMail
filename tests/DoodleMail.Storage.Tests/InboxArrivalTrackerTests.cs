// SPDX-License-Identifier: GPL-3.0-only

using DoodleMail.Desktop;
using DoodleMail.Storage;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	[TestFixture]
	public class InboxArrivalTrackerTests
	{
		[Test]
		public void ImapOnlyNotifiesForAdvancesWithinOneAccountAndGeneration ()
		{
			var tracker = new InboxArrivalTracker ();
			var account = Guid.NewGuid ();

			Assert.That (tracker.ObserveImap (account, 1, 200), Is.False);
			Assert.That (tracker.ObserveImap (Guid.NewGuid (), 1, 201), Is.False);
			Assert.That (tracker.ObserveImap (account, 1, 202), Is.True);
			Assert.That (tracker.ObserveImap (account, 1, 202), Is.False);
			Assert.That (tracker.ObserveImap (account, 2, 300), Is.False);
		}

		static Task<Stream> RetrieveAsync (int index, CancellationToken cancellationToken)
		{
			return Task.FromResult<Stream> (new MemoryStream ("Subject: Test\r\n\r\nOriginal"u8.ToArray ()));
		}

		/// <summary>
		/// Only a new, unsuppressed commit after the initial sync can trigger an alert, even across interrupted downloads.
		/// </summary>
		[Test]
		public async Task PopNotifiesOnlyForCommittedDeliveriesAfterInitialSync ()
		{
			var root = Directory.CreateTempSubdirectory ();

			try {
				using var store = new LocalStore (root.FullName);
				var book = new AccountBook (root.FullName);
				var account = new MailAccount (Guid.NewGuid (), MailHost.Pop3, "user", "pop.example.org", 995);
				var tracker = new InboxArrivalTracker ();
				var first = new PopDownload (store);
				var count = 0;

				Assert.ThrowsAsync<InvalidOperationException> (() => first.RunAsync (book, account, 2, ["a", "a"], RetrieveAsync,
					(_, _) => count++, default));
				await first.RunAsync (book, account, 2, ["a", "b"], RetrieveAsync, (_, _) => count++, default);
				Assert.That (tracker.ObservePop (account.Id, first), Is.False);

				var copies = store.CreateFolder ("Copies");
				var quiet = new PopDownload (store);
				var actions = new RuleActions (SuppressNotification: true) { CopyTo = [copies.Id] };

				store.SaveRules ([new MailRule (Guid.NewGuid (), "Quiet", new RuleCondition.AllMessages (), actions)]);
				await quiet.RunAsync (book, account, 3, ["b", "a", "c"], RetrieveAsync, (_, _) => count++, default);
				Assert.That (quiet.Folders, Is.EquivalentTo (new[] { LocalMailbox.Inbox, copies.Id }));
				Assert.That (tracker.ObservePop (account.Id, quiet), Is.False);
				Assert.That (count, Is.EqualTo (3));

				store.SaveRules ([]);
				var interrupted = new PopDownload (store);
				using var stop = new CancellationTokenSource ();

				Assert.ThrowsAsync<OperationCanceledException> (() => interrupted.RunAsync (book, account, 2, ["d", "e"], RetrieveAsync,
					(_, _) => stop.Cancel (), stop.Token));
				Assert.That (tracker.ObservePop (account.Id, interrupted), Is.True);
				Assert.That (store.GetPopReceipts (account.Id), Is.EquivalentTo (new[] { "a", "b", "c", "d" }));

				var retry = new PopDownload (store);
				await retry.RunAsync (book, account, 2, ["d", "c"], RetrieveAsync, (_, _) => count++, default);
				Assert.That (tracker.ObservePop (account.Id, retry), Is.False);
				Assert.That (count, Is.EqualTo (3));
			} finally {
				root.Delete (true);
			}
		}
	}
}
